using AwesomeAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Typewriter.Abstractions;
using Typewriter.Roslyn;
using Xunit;

namespace Typewriter.Roslyn.Tests;

[Collection("Roslyn metadata cache")]
public sealed class CSharpProjectMetadataProviderTests
{
    [Fact]
    public async Task GetMetadataExtractsTypesPropertiesCollectionsAndEnums()
    {
        var directory = CreateProjectDirectory();
        try
        {
            var projectPath = Path.Combine(path1: directory, path2: "Sample.csproj");
            await File.WriteAllTextAsync(
                path: projectPath,
                contents: """
                          <Project Sdk="Microsoft.NET.Sdk">
                            <PropertyGroup>
                              <TargetFramework>net10.0</TargetFramework>
                              <Nullable>enable</Nullable>
                              <ImplicitUsings>enable</ImplicitUsings>
                            </PropertyGroup>
                          </Project>
                          """);
            await File.WriteAllTextAsync(
                path: Path.Combine(path1: directory, path2: "Models.cs"),
                contents: """
                          namespace Sample;

                          using System;
                          using System.Collections.Generic;
                          using System.Threading.Tasks;

                          [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method | AttributeTargets.Parameter | AttributeTargets.Field)]
                          public sealed class GenerateFrontendTypeAttribute : Attribute
                          {
                          }

                          [AttributeUsage(AttributeTargets.Method)]
                          public sealed class HttpGetAttribute(string template) : Attribute
                          {
                          }

                          [AttributeUsage(AttributeTargets.Method)]
                          public sealed class ProducesResponseTypeAttribute(Type type, int statusCode) : Attribute
                          {
                          }

                          [AttributeUsage(AttributeTargets.Parameter)]
                          public sealed class FromRouteAttribute : Attribute
                          {
                          }

                          [AttributeUsage(AttributeTargets.Field)]
                          public sealed class EnumLabelAttribute(string label) : Attribute
                          {
                          }

                          public abstract class ControllerBase
                          {
                          }

                          /// <summary>Frontend user.</summary>
                          public sealed class User
                          {
                              /// <summary>Name shown to users.</summary>
                              public required string DisplayName { get; init; }

                              public string? Email { get; init; }

                              public IReadOnlyList<Order> Orders { get; init; } = [];

                              public IReadOnlyList<string?> Aliases { get; init; } = [];

                              public IReadOnlyDictionary<string, User?> RelatedUsers { get; init; } = new Dictionary<string, User?>();

                              public OrderStatus DefaultStatus { get; init; }

                              public string this[[FromRoute] int index, string? key]
                              {
                                  get => DisplayName;
                                  set { }
                              }
                          }

                          public sealed record Order(int Id, decimal Total);

                          public struct Money
                          {
                              public decimal Amount { get; set; }

                              public struct Token
                              {
                                  public int Value { get; set; }
                              }
                          }

                          [GenerateFrontendType]
                          public sealed class UsersController : ControllerBase
                          {
                              public const string ApiVersion = "v1";

                              [HttpGet("{id}")]
                              [ProducesResponseType(typeof(User), 200)]
                              public Task<User?> GetAsync([FromRoute] int id, string? filter = null) => Task.FromResult<User?>(null);
                          }

                          public static class AppConstants
                          {
                              public const int Answer = 42;
                          }

                          public enum OrderStatus
                          {
                              [EnumLabel("draft")]
                              Draft = 0,
                              Paid = 1
                          }
                          """);
            var provider = new CSharpProjectMetadataProvider();

            var metadata = await provider.GetMetadataAsync(
                project: new ProjectContext(ProjectPath: projectPath, WorkspacePath: directory),
                cancellationToken: CancellationToken.None);

            metadata.Diagnostics.Should().BeEmpty();
            var user = metadata.Types.Should().ContainSingle(type => type.Name == "User").Which;
            user.Kind.Should().Be(TypeMetadataKind.Class);
            user.Documentation.Should().Be("Frontend user.");
            user.Location.Should().NotBeNull();
            var email = user.Properties.Should().ContainSingle(property => property.Name == "Email").Which;
            email.Type.IsNullable.Should().BeTrue();
            var displayName = user.Properties.Should().ContainSingle(property => property.Name == "DisplayName").Which;
            displayName.Documentation.Should().Be("Name shown to users.");
            displayName.Location.Should().NotBeNull();
            var indexer = user.Properties.Should().ContainSingle(property => property.IsIndexer).Which;
            indexer.Parameters.Should().SatisfyRespectively(
                parameter =>
                {
                    parameter.Name.Should().Be("index");
                    parameter.Type.Name.Should().Be("Int32");
                    parameter.Attributes.Should().Contain(attribute => attribute.Name == "FromRoute");
                    parameter.ParentPropertyFullName.Should().Be(indexer.FullName);
                },
                parameter =>
                {
                    parameter.Name.Should().Be("key");
                    parameter.Type.IsNullable.Should().BeTrue();
                    parameter.ParentPropertyFullName.Should().Be(indexer.FullName);
                });
            var orders = user.Properties.Should().ContainSingle(property => property.Name == "Orders").Which;
            orders.Type.IsCollection.Should().BeTrue();
            orders.Type.ElementType.Should().NotBeNull();
            orders.Type.ElementType.Name.Should().Be("Order");
            var aliases = user.Properties.Should().ContainSingle(property => property.Name == "Aliases").Which;
            aliases.Type.IsCollection.Should().BeTrue();
            aliases.Type.ElementType.Should().NotBeNull();
            aliases.Type.ElementType.IsNullable.Should().BeTrue();
            var relatedUsers = user.Properties.Should().ContainSingle(property => property.Name == "RelatedUsers").Which;
            relatedUsers.Type.IsDictionary.Should().BeTrue();
            relatedUsers.Type.TypeArguments[index: 0].Name.Should().Be("String");
            relatedUsers.Type.TypeArguments[index: 1].IsNullable.Should().BeTrue();
            var defaultStatus = user.Properties.Should().ContainSingle(property => property.Name == "DefaultStatus").Which;
            defaultStatus.Type.IsEnum.Should().BeTrue();
            defaultStatus.Type.EnumValues.Select(selector: value => value.Name).Should().Equal("Draft", "Paid");
            var order = metadata.Types.Should().ContainSingle(type => type.Name == "Order").Which;
            order.Kind.Should().Be(TypeMetadataKind.Record);
            var money = metadata.Types.Should().ContainSingle(type => type.Name == "Money").Which;
            money.Kind.Should().Be(TypeMetadataKind.Struct);
            money.Properties.Should().Contain(property => property.Name == "Amount");
            money.NestedStructs.Should().Contain(nested => nested.Name == "Token");
            var controller = metadata.Types.Should().ContainSingle(type => type.Name == "UsersController").Which;
            controller.IsStatic.Should().BeFalse();
            var apiVersion = controller.Constants.Should().ContainSingle(constant => constant.Name == "ApiVersion").Which;
            apiVersion.Accessibility.Should().Be(MetadataAccessibility.Public);
            apiVersion.Value.Should().Be("v1");
            apiVersion.ParentTypeFullName.Should().Be(controller.FullName);
            var getAsync = controller.Methods.Should().ContainSingle(method => method.Name == "GetAsync").Which;
            getAsync.Accessibility.Should().Be(MetadataAccessibility.Public);
            getAsync.ReturnType.Name.Should().Be("Task");
            getAsync.ParentTypeFullName.Should().Be(controller.FullName);
            getAsync.Attributes.Should().Contain(attribute => attribute.Name == "HttpGet");
            getAsync.Attributes
                .Where(
                    predicate: attribute => attribute.Name == "ProducesResponseType"
                                            && attribute.Arguments.FirstOrDefault()?.Value == "typeof(Sample.User)")
                .Should()
                .ContainSingle();
            var id = getAsync.Parameters.Should().ContainSingle(parameter => parameter.Name == "id").Which;
            id.HasDefaultValue.Should().BeFalse();
            id.Attributes.Should().Contain(attribute => attribute.Name == "FromRoute");
            var filter = getAsync.Parameters.Should().ContainSingle(parameter => parameter.Name == "filter").Which;
            filter.Type.IsNullable.Should().BeTrue();
            filter.HasDefaultValue.Should().BeTrue();
            filter.DefaultValue.Should().Be("null");
            filter.ParentMethodFullName.Should().Be(getAsync.FullName);
            var constants = metadata.Types.Should().ContainSingle(type => type.Name == "AppConstants").Which;
            constants.IsStatic.Should().BeTrue();
            constants.Constants.Should().ContainSingle(constant => constant.Name == "Answer").Which.Value.Should().Be("42");
            var status = metadata.Types.Should().ContainSingle(type => type.Name == "OrderStatus").Which;
            status.EnumValues.Should().SatisfyRespectively(
                value =>
                {
                    value.Name.Should().Be("Draft");
                    value.Value.Should().Be(0);
                    value.ParentTypeFullName.Should().Be(status.FullName);
                    value.Attributes.Should().Contain(attribute => attribute.Name == "EnumLabel");
                },
                value =>
                {
                    value.Name.Should().Be("Paid");
                    value.Value.Should().Be(1);
                });
        }
        finally
        {
            await DeleteDirectoryWithRetryAsync(directory: directory);
        }
    }

    [Fact]
    public async Task GetMetadataLoadsWebSdkProjectWithRazorSourceGenerators()
    {
        var directory = CreateProjectDirectory();
        try
        {
            var projectPath = Path.Combine(path1: directory, path2: "WebSample.csproj");
            await File.WriteAllTextAsync(
                path: projectPath,
                contents: """
                          <Project Sdk="Microsoft.NET.Sdk.Web">
                            <PropertyGroup>
                              <TargetFramework>net10.0</TargetFramework>
                              <Nullable>enable</Nullable>
                            </PropertyGroup>
                          </Project>
                          """);
            await File.WriteAllTextAsync(
                path: Path.Combine(path1: directory, path2: "Model.cs"),
                contents: """
                          namespace WebSample;

                          public sealed class WeatherForecast
                          {
                              public string? Summary { get; init; }
                          }
                          """);
            var provider = new CSharpProjectMetadataProvider();

            var metadata = await provider.GetMetadataAsync(
                project: new ProjectContext(ProjectPath: projectPath, WorkspacePath: directory),
                cancellationToken: CancellationToken.None);

            metadata.Diagnostics.Should().BeEmpty();
            metadata.Types.Should().ContainSingle(type => type.Name == "WeatherForecast");
        }
        finally
        {
            await DeleteDirectoryWithRetryAsync(directory: directory);
        }
    }

    [Fact]
    public async Task GetMetadataUsesNullableContextAtDeclarationPosition()
    {
        var directory = CreateProjectDirectory();
        try
        {
            var projectPath = Path.Combine(path1: directory, path2: "Sample.csproj");
            await File.WriteAllTextAsync(
                path: projectPath,
                contents: """
                          <Project Sdk="Microsoft.NET.Sdk">
                            <PropertyGroup>
                              <TargetFramework>net10.0</TargetFramework>
                              <Nullable>enable</Nullable>
                              <ImplicitUsings>enable</ImplicitUsings>
                            </PropertyGroup>
                          </Project>
                          """);
            await File.WriteAllTextAsync(
                path: Path.Combine(path1: directory, path2: "NullableRegions.cs"),
                contents: """
                          #nullable enable
                          using System.Collections.Generic;
                          using System.Threading.Tasks;

                          namespace Sample;

                          public sealed class EnabledRegion
                          {
                              public string? OptionalName { get; init; }

                              public IReadOnlyList<string?> OptionalAliases { get; init; } = [];

                              public IReadOnlyDictionary<string, EnabledRegion?> RelatedItems { get; init; } =
                                  new Dictionary<string, EnabledRegion?>();

                              public Task<EnabledRegion?> GetAsync() => Task.FromResult<EnabledRegion?>(null);
                          }

                          #nullable disable

                          public sealed class DisabledRegion
                          {
                              public string Name { get; init; }
                          }

                          #nullable restore

                          public sealed class RestoredRegion
                          {
                              public string? OptionalName { get; init; }
                          }
                          """);
            var provider = new CSharpProjectMetadataProvider();

            var metadata = await provider.GetMetadataAsync(
                project: new ProjectContext(ProjectPath: projectPath, WorkspacePath: directory),
                cancellationToken: CancellationToken.None);

            metadata.Diagnostics.Should().BeEmpty();
            var enabled = metadata.Types.Should().ContainSingle(type => type.Name == "EnabledRegion").Which;
            enabled.IsNullableAware.Should().BeTrue();
            enabled.Properties.Should().ContainSingle(property => property.Name == "OptionalName").Which.Type.IsNullable.Should().BeTrue();
            var optionalAliases = enabled.Properties.Should().ContainSingle(property => property.Name == "OptionalAliases").Which;
            optionalAliases.Type.ElementType.Should().NotBeNull();
            optionalAliases.Type.ElementType.IsNullable.Should().BeTrue();
            var relatedItems = enabled.Properties.Should().ContainSingle(property => property.Name == "RelatedItems").Which;
            relatedItems.Type.IsDictionary.Should().BeTrue();
            relatedItems.Type.TypeArguments[index: 1].IsNullable.Should().BeTrue();
            var getAsync = enabled.Methods.Should().ContainSingle(method => method.Name == "GetAsync").Which;
            getAsync.ReturnType.TypeArguments[index: 0].IsNullable.Should().BeTrue();

            var disabled = metadata.Types.Should().ContainSingle(type => type.Name == "DisabledRegion").Which;
            disabled.IsNullableAware.Should().BeFalse();

            var restored = metadata.Types.Should().ContainSingle(type => type.Name == "RestoredRegion").Which;
            restored.IsNullableAware.Should().BeTrue();
            restored.Properties.Should().ContainSingle(property => property.Name == "OptionalName").Which.Type.IsNullable.Should().BeTrue();
        }
        finally
        {
            await DeleteDirectoryWithRetryAsync(directory: directory);
        }
    }

    [Fact]
    public async Task GetMetadataHandlesAllowedValuesAttributeWithNullAndConstants()
    {
        var directory = CreateProjectDirectory();
        try
        {
            var projectPath = Path.Combine(path1: directory, path2: "Sample.csproj");
            await File.WriteAllTextAsync(
                path: projectPath,
                contents: """
                          <Project Sdk="Microsoft.NET.Sdk">
                            <PropertyGroup>
                              <TargetFramework>net10.0</TargetFramework>
                              <Nullable>enable</Nullable>
                              <ImplicitUsings>enable</ImplicitUsings>
                            </PropertyGroup>
                          </Project>
                          """);
            await File.WriteAllTextAsync(
                path: Path.Combine(path1: directory, path2: "Models.cs"),
                contents: """
                          namespace Sample;

                          using System.ComponentModel.DataAnnotations;

                          public static class TestPseudoEnum
                          {
                              public const string Value1 = "value1";
                              public const string Value2 = "value2";
                          }

                          public sealed record Test
                          {
                              [AllowedValues(null, TestPseudoEnum.Value1, TestPseudoEnum.Value2)]
                              public string? PseudoEnum { get; init; }
                          }
                          """);
            var provider = new CSharpProjectMetadataProvider();

            var metadata = await provider.GetMetadataAsync(
                project: new ProjectContext(ProjectPath: projectPath, WorkspacePath: directory),
                cancellationToken: CancellationToken.None);

            metadata.Diagnostics.Should().BeEmpty();
            var test = metadata.Types.Should().ContainSingle(type => type.Name == "Test").Which;
            var pseudoEnum = test.Properties.Should().ContainSingle(property => property.Name == "PseudoEnum").Which;
            var allowedValues = pseudoEnum.Attributes.Should().ContainSingle(attribute => attribute.Name == "AllowedValues").Which;
            var argument = allowedValues.Arguments.Should().ContainSingle().Which;
            argument.Value.Should().Contain("value1");
            argument.Value.Should().Contain("value2");
        }
        finally
        {
            await DeleteDirectoryWithRetryAsync(directory: directory);
        }
    }

    [Fact]
    public async Task GetMetadataPreservesExplicitNullableAnnotationsWhenProjectNullableIsNotEnabled()
    {
        var directory = CreateProjectDirectory();
        try
        {
            var projectPath = Path.Combine(path1: directory, path2: "Sample.csproj");
            await File.WriteAllTextAsync(
                path: projectPath,
                contents: """
                          <Project Sdk="Microsoft.NET.Sdk">
                            <PropertyGroup>
                              <TargetFramework>net10.0</TargetFramework>
                            </PropertyGroup>
                          </Project>
                          """);
            await File.WriteAllTextAsync(
                path: Path.Combine(path1: directory, path2: "Model.cs"),
                contents: """
                          namespace Sample;

                          public sealed class CombinedQueryModel
                          {
                              public string FirstName { get; set; } = string.Empty;

                              public string? MiddleName { get; set; }
                          }
                          """);
            var provider = new CSharpProjectMetadataProvider();

            var metadata = await provider.GetMetadataAsync(
                project: new ProjectContext(ProjectPath: projectPath, WorkspacePath: directory),
                cancellationToken: CancellationToken.None);

            metadata.Diagnostics.Should().BeEmpty();
            var type = metadata.Types.Should().ContainSingle(type => type.Name == "CombinedQueryModel").Which;
            type.Properties.Should().ContainSingle(property => property.Name == "FirstName").Which.Type.IsNullable.Should().BeFalse();
            type.Properties.Should().ContainSingle(property => property.Name == "MiddleName").Which.Type.IsNullable.Should().BeTrue();
        }
        finally
        {
            await DeleteDirectoryWithRetryAsync(directory: directory);
        }
    }

    [Fact]
    public async Task GetMetadataExtractsCodeModelParityMembers()
    {
        var directory = CreateProjectDirectory();
        try
        {
            var projectPath = Path.Combine(path1: directory, path2: "Sample.csproj");
            await File.WriteAllTextAsync(
                path: projectPath,
                contents: """
                          <Project Sdk="Microsoft.NET.Sdk">
                            <PropertyGroup>
                              <TargetFramework>net10.0</TargetFramework>
                              <Nullable>enable</Nullable>
                              <ImplicitUsings>enable</ImplicitUsings>
                            </PropertyGroup>
                          </Project>
                          """);
            var sourcePath = Path.Combine(path1: directory, path2: "Parity.cs");
            await File.WriteAllTextAsync(
                path: sourcePath,
                contents: """
                          namespace Sample;

                          using System;

                          public delegate string TopLevelDelegate(int value);

                          public abstract class BaseModel
                          {
                              public abstract string AbstractName { get; }
                          }

                          public interface IModel
                          {
                          }

                          /// <summary>
                          /// Outer model summary.
                          /// </summary>
                          public class Outer<T> : BaseModel, IModel
                          {
                              /// <summary>Instance field summary.</summary>
                              public string InstanceField = "";

                              /// <summary>Static label summary.</summary>
                              public static readonly string StaticLabel = "ready";

                              /// <summary>Changed event summary.</summary>
                              public event EventHandler? Changed;

                              public override string AbstractName { get; } = "";

                              public virtual (string Name, int Count) Pair { get; init; }

                              public delegate TResult Mapper<TArg, TResult>(TArg value);

                              public class NestedClass
                              {
                              }

                              public record NestedRecord;

                              public enum NestedEnum
                              {
                                  One = 1
                              }

                              public interface INested
                              {
                              }

                              /// <summary>
                              /// Echoes a value.
                              /// </summary>
                              /// <param name="value">Value description.</param>
                              /// <returns>Return description.</returns>
                              public string Echo<TMethod>(string value) => value;
                          }
                          """);
            var provider = new CSharpProjectMetadataProvider();

            var metadata = await provider.GetMetadataAsync(
                project: new ProjectContext(ProjectPath: projectPath, WorkspacePath: directory),
                cancellationToken: CancellationToken.None);

            metadata.Diagnostics.Should().BeEmpty();
            var topLevelDelegate = metadata.Delegates.Should().ContainSingle(item => item.Name == "TopLevelDelegate").Which;
            topLevelDelegate.ReturnType.Name.Should().Be("String");
            topLevelDelegate.Parameters.Should().ContainSingle().Which.Name.Should().Be("value");

            var outer = metadata.Types.Should().ContainSingle(type => type.FullName == "Sample.Outer").Which;
            outer.DocComment.Should().NotBeNull();
            outer.DocComment.Summary.Should().Be("Outer model summary.");
            outer.FileLocations.Should().ContainSingle().Which.Should().Be(Path.GetFullPath(path: sourcePath));
            outer.TypeParameters.Should().ContainSingle().Which.Name.Should().Be("T");
            outer.BaseTypes.Should().Contain(type => type.Name == "BaseModel");
            outer.BaseTypes.Should().Contain(type => type.Name == "IModel");

            var field = outer.Fields.Should().ContainSingle(item => item.Name == "InstanceField").Which;
            field.DocComment.Should().NotBeNull();
            field.DocComment.Summary.Should().Be("Instance field summary.");
            var staticField = outer.StaticReadOnlyFields.Should().ContainSingle(item => item.Name == "StaticLabel").Which;
            staticField.Value.Should().Be("ready");
            staticField.DocComment.Should().NotBeNull();
            staticField.DocComment.Summary.Should().Be("Static label summary.");
            var changed = outer.Events.Should().ContainSingle(item => item.Name == "Changed").Which;
            changed.DocComment.Should().NotBeNull();
            changed.DocComment.Summary.Should().Be("Changed event summary.");

            var mapper = outer.Delegates.Should().ContainSingle(item => item.Name == "Mapper").Which;
            mapper.IsGeneric.Should().BeTrue();
            mapper.TypeParameters.Select(selector: item => item.Name).Should().Equal("TArg", "TResult");
            mapper.Parameters.Should().ContainSingle().Which.Name.Should().Be("value");

            outer.NestedClasses.Should().Contain(type => type.Name == "NestedClass");
            outer.NestedRecords.Should().Contain(type => type.Name == "NestedRecord");
            outer.NestedEnums.Should().Contain(type => type.Name == "NestedEnum");
            outer.NestedInterfaces.Should().Contain(type => type.Name == "INested");

            var pair = outer.Properties.Should().ContainSingle(property => property.Name == "Pair").Which;
            pair.IsVirtual.Should().BeTrue();
            pair.Type.IsValueTuple.Should().BeTrue();
            pair.Type.TupleElements.Select(selector: element => element.Name).Should().Equal("Name", "Count");

            var echo = outer.Methods.Should().ContainSingle(method => method.Name == "Echo").Which;
            echo.IsGeneric.Should().BeTrue();
            echo.TypeParameters.Should().ContainSingle().Which.Name.Should().Be("TMethod");
            echo.DocComment.Should().NotBeNull();
            echo.DocComment.Summary.Should().Be("Echoes a value.");
            echo.DocComment.Returns.Should().Be("Return description.");
            var valueComment = echo.DocComment.Parameters.Should().ContainSingle().Which;
            valueComment.Name.Should().Be("value");
            valueComment.Description.Should().Be("Value description.");
        }
        finally
        {
            await DeleteDirectoryWithRetryAsync(directory: directory);
        }
    }

    [Fact]
    public async Task GetMetadataPreservesInlineElementsInDocComments()
    {
        var directory = CreateProjectDirectory();
        try
        {
            var projectPath = Path.Combine(path1: directory, path2: "Sample.csproj");
            await File.WriteAllTextAsync(
                path: projectPath,
                contents: """
                          <Project Sdk="Microsoft.NET.Sdk">
                            <PropertyGroup>
                              <TargetFramework>net10.0</TargetFramework>
                              <Nullable>enable</Nullable>
                              <ImplicitUsings>enable</ImplicitUsings>
                            </PropertyGroup>
                          </Project>
                          """);
            await File.WriteAllTextAsync(
                path: Path.Combine(path1: directory, path2: "Models.cs"),
                contents: """
                          namespace Sample;

                          /// <summary>Target type.</summary>
                          public class GeometryFieldType
                          {
                          }

                          /// <summary>
                          /// Defines the types of a <see cref="GeometryFieldType"/>.
                          /// </summary>
                          public class GeometryHolder
                          {
                              /// <summary>Gets a value.</summary>
                              /// <param name="index">The index of the <see cref="GeometryFieldType"/> to return.</param>
                              /// <returns>The <see cref="GeometryFieldType"/> instance.</returns>
                              public GeometryFieldType Get(int index)
                              {
                                  return new GeometryFieldType();
                              }
                          }
                          """);
            var provider = new CSharpProjectMetadataProvider();

            var metadata = await provider.GetMetadataAsync(
                project: new ProjectContext(ProjectPath: projectPath, WorkspacePath: directory),
                cancellationToken: CancellationToken.None);

            metadata.Diagnostics.Should().BeEmpty();
            var holder = metadata.Types.Should().ContainSingle(type => type.Name == "GeometryHolder").Which;
            holder.DocComment.Should().NotBeNull();
            holder.DocComment.Summary.Should().Contain("Defines the types of a");
            holder.DocComment.Summary.Should().Contain("<see cref=\"T:");
            holder.DocComment.Summary.Should().Contain("GeometryFieldType");

            var get = holder.Methods.Should().ContainSingle(method => method.Name == "Get").Which;
            get.DocComment.Should().NotBeNull();
            get.DocComment.Returns.Should().Contain("<see cref=\"T:");
            get.DocComment.Returns.Should().Contain("GeometryFieldType");

            var indexParam = get.DocComment.Parameters.Should().ContainSingle().Which;
            indexParam.Name.Should().Be("index");
            indexParam.Description.Should().Contain("<see cref=\"T:");
            indexParam.Description.Should().Contain("GeometryFieldType");
        }
        finally
        {
            await DeleteDirectoryWithRetryAsync(directory: directory);
        }
    }

    [Fact]
    public async Task GetMetadataMapsPropertyAccessibilityFromDeclarationAndGetterIssue145()
    {
        var directory = CreateProjectDirectory();
        try
        {
            var projectPath = Path.Combine(path1: directory, path2: "Sample.csproj");
            await File.WriteAllTextAsync(
                path: projectPath,
                contents: """
                          <Project Sdk="Microsoft.NET.Sdk">
                            <PropertyGroup>
                              <TargetFramework>net10.0</TargetFramework>
                              <Nullable>enable</Nullable>
                              <ImplicitUsings>enable</ImplicitUsings>
                            </PropertyGroup>
                          </Project>
                          """);
            await File.WriteAllTextAsync(
                path: Path.Combine(path1: directory, path2: "Models.cs"),
                contents: """
                          namespace Sample;

                          public sealed class VisibilityModel
                          {
                              public string Open { get; set; } = string.Empty;

                              public string PublicGetInternalSet { get; internal set; } = string.Empty;

                              public string PublicGetPrivateSet { get; private set; } = string.Empty;

                              public string InternalGetter { internal get; set; } = string.Empty;

                              internal string InternalProp { get; set; } = string.Empty;

                              public string PrivateGetter { private get; set; } = string.Empty;

                              public string WriteOnly { set { } }
                          }

                          internal sealed class InternalModel
                          {
                              public string Cursor { get; set; } = string.Empty;
                          }
                          """);
            var provider = new CSharpProjectMetadataProvider();

            var metadata = await provider.GetMetadataAsync(
                project: new ProjectContext(ProjectPath: projectPath, WorkspacePath: directory),
                cancellationToken: CancellationToken.None);

            metadata.Diagnostics.Should().BeEmpty();
            var visibilityModel = metadata.Types.Should().ContainSingle(type => type.Name == "VisibilityModel").Which;
            visibilityModel.Accessibility.Should().Be(MetadataAccessibility.Public);
            visibilityModel.Properties.Should().ContainSingle(property => property.Name == "Open")
                .Which.Accessibility.Should().Be(MetadataAccessibility.Public);
            visibilityModel.Properties.Should().ContainSingle(property => property.Name == "PublicGetInternalSet")
                .Which.Accessibility.Should().Be(MetadataAccessibility.Public);
            visibilityModel.Properties.Should().ContainSingle(property => property.Name == "PublicGetPrivateSet")
                .Which.Accessibility.Should().Be(MetadataAccessibility.Public);
            visibilityModel.Properties.Should().ContainSingle(property => property.Name == "InternalGetter")
                .Which.Accessibility.Should().Be(MetadataAccessibility.Internal);
            visibilityModel.Properties.Should().ContainSingle(property => property.Name == "InternalProp")
                .Which.Accessibility.Should().Be(MetadataAccessibility.Internal);
            visibilityModel.Properties.Should().NotContain(property => property.Name == "PrivateGetter");
            visibilityModel.Properties.Should().NotContain(property => property.Name == "WriteOnly");

            var internalModel = metadata.Types.Should().ContainSingle(type => type.Name == "InternalModel").Which;
            internalModel.Accessibility.Should().Be(MetadataAccessibility.Internal);
        }
        finally
        {
            await DeleteDirectoryWithRetryAsync(directory: directory);
        }
    }

    [Fact]
    public async Task GetMetadataCompilesProjectReferencesSeparatelyBeforeMergingMetadata()
    {
        var directory = CreateProjectDirectory();
        try
        {
            await File.WriteAllTextAsync(
                path: Path.Combine(path1: directory, path2: "Directory.Build.props"),
                contents: """
                          <Project>
                            <PropertyGroup>
                              <NuGetAudit>false</NuGetAudit>
                            </PropertyGroup>
                          </Project>
                          """);
            var libADirectory = Path.Combine(path1: directory, path2: "LibA");
            var libBDirectory = Path.Combine(path1: directory, path2: "LibB");
            var appDirectory = Path.Combine(path1: directory, path2: "App");
            Directory.CreateDirectory(path: libADirectory);
            Directory.CreateDirectory(path: libBDirectory);
            Directory.CreateDirectory(path: appDirectory);

            await File.WriteAllTextAsync(
                path: Path.Combine(path1: libADirectory, path2: "LibA.csproj"),
                contents: """
                          <Project Sdk="Microsoft.NET.Sdk">
                            <PropertyGroup>
                              <TargetFramework>net10.0</TargetFramework>
                              <ImplicitUsings>enable</ImplicitUsings>
                              <Nullable>enable</Nullable>
                            </PropertyGroup>
                            <ItemGroup>
                              <PackageReference Include="Newtonsoft.Json" Version="12.0.3" />
                            </ItemGroup>
                          </Project>
                          """);
            await File.WriteAllTextAsync(
                path: Path.Combine(path1: libADirectory, path2: "HelperA.cs"),
                contents: """
                          using Newtonsoft.Json;

                          namespace LibA;

                          public static class HelperA
                          {
                              public static string Serialize(object value) => JsonConvert.SerializeObject(value);
                          }
                          """);
            await File.WriteAllTextAsync(
                path: Path.Combine(path1: libBDirectory, path2: "LibB.csproj"),
                contents: """
                          <Project Sdk="Microsoft.NET.Sdk">
                            <PropertyGroup>
                              <TargetFramework>net10.0</TargetFramework>
                              <ImplicitUsings>enable</ImplicitUsings>
                              <Nullable>enable</Nullable>
                            </PropertyGroup>
                            <ItemGroup>
                              <PackageReference Include="Newtonsoft.Json" Version="13.0.3" />
                            </ItemGroup>
                          </Project>
                          """);
            await File.WriteAllTextAsync(
                path: Path.Combine(path1: libBDirectory, path2: "HelperB.cs"),
                contents: """
                          using Newtonsoft.Json;

                          namespace LibB;

                          public static class HelperB
                          {
                              public static string Serialize(object value) => JsonConvert.SerializeObject(value);
                          }
                          """);

            var appProjectPath = Path.Combine(path1: appDirectory, path2: "App.csproj");
            await File.WriteAllTextAsync(
                path: appProjectPath,
                contents: """
                          <Project Sdk="Microsoft.NET.Sdk">
                            <PropertyGroup>
                              <TargetFramework>net10.0</TargetFramework>
                              <ImplicitUsings>enable</ImplicitUsings>
                              <Nullable>enable</Nullable>
                            </PropertyGroup>
                            <ItemGroup>
                              <ProjectReference Include="..\LibA\LibA.csproj" />
                              <ProjectReference Include="..\LibB\LibB.csproj" />
                            </ItemGroup>
                          </Project>
                          """);
            await File.WriteAllTextAsync(
                path: Path.Combine(path1: appDirectory, path2: "MyModel.cs"),
                contents: """
                          namespace App;

                          public sealed class MyModel
                          {
                              public int Id { get; set; }
                          }
                          """);
            var provider = new CSharpProjectMetadataProvider();

            var metadata = await provider.GetMetadataAsync(
                project: new ProjectContext(ProjectPath: appProjectPath, WorkspacePath: directory),
                cancellationToken: CancellationToken.None);

            metadata.Diagnostics.Should().BeEmpty();
            metadata.Types.Should().Contain(type => type.FullName == "App.MyModel");
            metadata.Types.Should().Contain(type => type.FullName == "LibA.HelperA");
            metadata.Types.Should().Contain(type => type.FullName == "LibB.HelperB");
        }
        finally
        {
            await DeleteDirectoryWithRetryAsync(directory: directory);
        }
    }

    [Fact]
    public async Task GetMetadataCompilesWithTransitivelyReferencedProject()
    {
        var directory = CreateProjectDirectory();
        try
        {
            var leafDirectory = Path.Combine(path1: directory, path2: "Leaf");
            var midDirectory = Path.Combine(path1: directory, path2: "Mid");
            var appDirectory = Path.Combine(path1: directory, path2: "App");
            Directory.CreateDirectory(path: leafDirectory);
            Directory.CreateDirectory(path: midDirectory);
            Directory.CreateDirectory(path: appDirectory);

            await File.WriteAllTextAsync(
                path: Path.Combine(path1: leafDirectory, path2: "Leaf.csproj"),
                contents: """
                          <Project Sdk="Microsoft.NET.Sdk">
                            <PropertyGroup>
                              <TargetFramework>net10.0</TargetFramework>
                              <ImplicitUsings>enable</ImplicitUsings>
                              <Nullable>enable</Nullable>
                            </PropertyGroup>
                          </Project>
                          """);
            await File.WriteAllTextAsync(
                path: Path.Combine(path1: leafDirectory, path2: "Widget.cs"),
                contents: """
                          namespace Leaf;

                          public sealed class Widget
                          {
                              public int Id { get; set; }
                          }
                          """);

            await File.WriteAllTextAsync(
                path: Path.Combine(path1: midDirectory, path2: "Mid.csproj"),
                contents: """
                          <Project Sdk="Microsoft.NET.Sdk">
                            <PropertyGroup>
                              <TargetFramework>net10.0</TargetFramework>
                              <ImplicitUsings>enable</ImplicitUsings>
                              <Nullable>enable</Nullable>
                            </PropertyGroup>
                            <ItemGroup>
                              <ProjectReference Include="..\Leaf\Leaf.csproj" />
                            </ItemGroup>
                          </Project>
                          """);
            await File.WriteAllTextAsync(
                path: Path.Combine(path1: midDirectory, path2: "MidMarker.cs"),
                contents: """
                          namespace Mid;

                          public sealed class MidMarker
                          {
                          }
                          """);

            var appProjectPath = Path.Combine(path1: appDirectory, path2: "App.csproj");
            await File.WriteAllTextAsync(
                path: appProjectPath,
                contents: """
                          <Project Sdk="Microsoft.NET.Sdk">
                            <PropertyGroup>
                              <TargetFramework>net10.0</TargetFramework>
                              <ImplicitUsings>enable</ImplicitUsings>
                              <Nullable>enable</Nullable>
                            </PropertyGroup>
                            <ItemGroup>
                              <ProjectReference Include="..\Mid\Mid.csproj" />
                            </ItemGroup>
                          </Project>
                          """);
            await File.WriteAllTextAsync(
                path: Path.Combine(path1: appDirectory, path2: "MyModel.cs"),
                contents: """
                          using Leaf;

                          namespace App;

                          public sealed class MyModel
                          {
                              public Widget Thing { get; set; } = new();
                          }
                          """);
            var provider = new CSharpProjectMetadataProvider();

            var metadata = await provider.GetMetadataAsync(
                project: new ProjectContext(ProjectPath: appProjectPath, WorkspacePath: directory),
                cancellationToken: CancellationToken.None);

            metadata.Diagnostics.Should().BeEmpty();
            metadata.Types.Should().Contain(type => type.FullName == "Leaf.Widget");
            var model = metadata.Types.Should().ContainSingle(type => type.FullName == "App.MyModel").Which;
            var thing = model.Properties.Should().ContainSingle(property => property.Name == "Thing").Which;
            thing.Type.FullName.Should().Be("Leaf.Widget");
        }
        finally
        {
            await DeleteDirectoryWithRetryAsync(directory: directory);
        }
    }

    [Theory]
    [InlineData("Leaf", false)]
    [InlineData("Company.Leaf", false)]
    [InlineData("Company.Leaf", true)]
    public async Task GetMetadataIgnoresBuiltOutputOfReferencedProject(string assemblyName, bool produceReferenceAssembly)
    {
        var directory = CreateProjectDirectory();
        try
        {
            var leafDirectory = Path.Combine(path1: directory, path2: "Leaf");
            var leafBuildDirectory = Path.Combine(path1: leafDirectory, path2: produceReferenceAssembly ? "obj" : "bin", path3: "Debug", path4: "net10.0");
            var leafOutputDirectory = produceReferenceAssembly ? Path.Combine(path1: leafBuildDirectory, path2: "ref") : leafBuildDirectory;
            var appDirectory = Path.Combine(path1: directory, path2: "App");
            Directory.CreateDirectory(path: leafOutputDirectory);
            Directory.CreateDirectory(path: appDirectory);

            const string WidgetSource = "namespace Leaf; public sealed class Widget { public int Id { get; set; } }";
            await File.WriteAllTextAsync(
                path: Path.Combine(path1: leafDirectory, path2: "Leaf.csproj"),
                contents: $"""
                           <Project Sdk="Microsoft.NET.Sdk">
                             <PropertyGroup>
                               <TargetFramework>net10.0</TargetFramework>
                               <AssemblyName>{assemblyName}</AssemblyName>
                               <ProduceReferenceAssembly>{(produceReferenceAssembly ? "true" : "false")}</ProduceReferenceAssembly>
                             </PropertyGroup>
                           </Project>
                           """);
            await File.WriteAllTextAsync(path: Path.Combine(path1: leafDirectory, path2: "Widget.cs"), contents: WidgetSource);
            EmitAssembly(
                path: Path.Combine(path1: leafOutputDirectory, path2: assemblyName + ".dll"),
                assemblyName: assemblyName,
                source: "[assembly: System.Reflection.AssemblyVersion(\"1.0.0.0\")] " + WidgetSource);

            var appProjectPath = Path.Combine(path1: appDirectory, path2: "App.csproj");
            await File.WriteAllTextAsync(
                path: appProjectPath,
                contents: """
                          <Project Sdk="Microsoft.NET.Sdk">
                            <PropertyGroup>
                              <TargetFramework>net10.0</TargetFramework>
                            </PropertyGroup>
                            <ItemGroup>
                              <ProjectReference Include="..\Leaf\Leaf.csproj" />
                            </ItemGroup>
                          </Project>
                          """);
            await File.WriteAllTextAsync(
                path: Path.Combine(path1: appDirectory, path2: "MyModel.cs"),
                contents: "namespace App; public sealed class MyModel { public Leaf.Widget Widget { get; set; } = new(); }");
            var provider = new CSharpProjectMetadataProvider();

            var metadata = await provider.GetMetadataAsync(
                project: new ProjectContext(ProjectPath: appProjectPath, WorkspacePath: directory),
                cancellationToken: CancellationToken.None);

            metadata.Diagnostics.Should().BeEmpty();
            var model = metadata.Types.Should().ContainSingle(type => type.FullName == "App.MyModel").Which;
            model.Properties.Should().ContainSingle(property => property.Name == "Widget").Which.Type.FullName.Should().Be("Leaf.Widget");
        }
        finally
        {
            await DeleteDirectoryWithRetryAsync(directory: directory);
        }
    }

    [Fact]
    public async Task GetMetadataDoesNotLeakReferencedProjectImplicitGlobalUsings()
    {
        var directory = CreateProjectDirectory();
        try
        {
            var leafDirectory = Path.Combine(path1: directory, path2: "Leaf");
            var coreDirectory = Path.Combine(path1: directory, path2: "Core");
            Directory.CreateDirectory(path: leafDirectory);
            Directory.CreateDirectory(path: Path.Combine(path1: coreDirectory, path2: "Models"));

            await File.WriteAllTextAsync(
                path: Path.Combine(path1: leafDirectory, path2: "Leaf.csproj"),
                contents: """
                          <Project Sdk="Microsoft.NET.Sdk">
                            <PropertyGroup>
                              <TargetFramework>net10.0</TargetFramework>
                              <ImplicitUsings>enable</ImplicitUsings>
                              <Nullable>enable</Nullable>
                            </PropertyGroup>
                          </Project>
                          """);
            await File.WriteAllTextAsync(
                path: Path.Combine(path1: leafDirectory, path2: "LeafMarker.cs"),
                contents: """
                          namespace Leaf;

                          public sealed class LeafMarker
                          {
                          }
                          """);

            var coreProjectPath = Path.Combine(path1: coreDirectory, path2: "Core.csproj");
            await File.WriteAllTextAsync(
                path: coreProjectPath,
                contents: """
                          <Project Sdk="Microsoft.NET.Sdk">
                            <PropertyGroup>
                              <TargetFramework>net10.0</TargetFramework>
                              <ImplicitUsings>disable</ImplicitUsings>
                              <Nullable>enable</Nullable>
                            </PropertyGroup>
                            <ItemGroup>
                              <ProjectReference Include="..\Leaf\Leaf.csproj" />
                            </ItemGroup>
                          </Project>
                          """);
            await File.WriteAllTextAsync(
                path: Path.Combine(path1: coreDirectory, path2: "Models", path3: "File.cs"),
                contents: """
                          namespace Core.Models;

                          public sealed class File
                          {
                          }
                          """);
            await File.WriteAllTextAsync(
                path: Path.Combine(path1: coreDirectory, path2: "MyModel.cs"),
                contents: """
                          using Core.Models;

                          namespace Core;

                          public sealed class MyModel
                          {
                              public File Attachment { get; set; } = new();
                          }
                          """);
            var provider = new CSharpProjectMetadataProvider();

            var metadata = await provider.GetMetadataAsync(
                project: new ProjectContext(ProjectPath: coreProjectPath, WorkspacePath: directory),
                cancellationToken: CancellationToken.None);

            metadata.Diagnostics.Should().BeEmpty();
            var model = metadata.Types.Should().ContainSingle(type => type.FullName == "Core.MyModel").Which;
            var attachment = model.Properties.Should().ContainSingle(property => property.Name == "Attachment").Which;
            attachment.Type.FullName.Should().Be("Core.Models.File");
        }
        finally
        {
            await DeleteDirectoryWithRetryAsync(directory: directory);
        }
    }

    [Fact]
    public async Task GetMetadataLoadsReferencedProjectWithItsOwnTargetFramework()
    {
        var directory = CreateProjectDirectory();
        try
        {
            var libraryDirectory = Path.Combine(path1: directory, path2: "Library");
            var appDirectory = Path.Combine(path1: directory, path2: "App");
            Directory.CreateDirectory(path: libraryDirectory);
            Directory.CreateDirectory(path: appDirectory);

            await File.WriteAllTextAsync(
                path: Path.Combine(path1: libraryDirectory, path2: "Library.csproj"),
                contents: """
                          <Project Sdk="Microsoft.NET.Sdk">
                            <PropertyGroup>
                              <TargetFramework>netstandard2.0</TargetFramework>
                            </PropertyGroup>
                          </Project>
                          """);
            await File.WriteAllTextAsync(
                path: Path.Combine(path1: libraryDirectory, path2: "Widget.cs"),
                contents: """
                          namespace Library;

                          #if NETSTANDARD2_0
                          public sealed class Widget
                          {
                              public int Id { get; set; }
                          }
                          #endif
                          """);

            var appProjectPath = Path.Combine(path1: appDirectory, path2: "App.csproj");
            await File.WriteAllTextAsync(
                path: appProjectPath,
                contents: """
                          <Project Sdk="Microsoft.NET.Sdk">
                            <PropertyGroup>
                              <TargetFramework>net10.0</TargetFramework>
                            </PropertyGroup>
                            <ItemGroup>
                              <ProjectReference Include="..\Library\Library.csproj" />
                            </ItemGroup>
                          </Project>
                          """);
            await File.WriteAllTextAsync(
                path: Path.Combine(path1: appDirectory, path2: "MyModel.cs"),
                contents: "namespace App; public sealed class MyModel { public Library.Widget Widget { get; set; } = new(); }");
            var provider = new CSharpProjectMetadataProvider();

            var metadata = await provider.GetMetadataAsync(
                project: new ProjectContext(ProjectPath: appProjectPath, WorkspacePath: directory, TargetFramework: "net10.0"),
                cancellationToken: CancellationToken.None);

            metadata.Diagnostics.Should().BeEmpty();
            metadata.Types.Should().Contain(type => type.FullName == "Library.Widget");
        }
        finally
        {
            await DeleteDirectoryWithRetryAsync(directory: directory);
        }
    }

    [Fact]
    public async Task GetMetadataPropagatesLoadedTargetFrameworkToTransitiveAndDiamondProjectReferences()
    {
        var directory = CreateProjectDirectory();
        try
        {
            var leafDirectory = Path.Combine(path1: directory, path2: "Leaf");
            var midDirectory = Path.Combine(path1: directory, path2: "Mid");
            var appDirectory = Path.Combine(path1: directory, path2: "App");
            Directory.CreateDirectory(path: leafDirectory);
            Directory.CreateDirectory(path: midDirectory);
            Directory.CreateDirectory(path: appDirectory);

            await File.WriteAllTextAsync(
                path: Path.Combine(path1: leafDirectory, path2: "Leaf.csproj"),
                contents: """
                          <Project Sdk="Microsoft.NET.Sdk">
                            <PropertyGroup>
                              <TargetFrameworks>netstandard2.0;net10.0</TargetFrameworks>
                            </PropertyGroup>
                          </Project>
                          """);
            await File.WriteAllTextAsync(
                path: Path.Combine(path1: leafDirectory, path2: "LeafModel.cs"),
                contents: """
                          namespace Leaf;

                          public sealed class LeafModel
                          {
                          #if NETSTANDARD2_0
                              public int StandardValue { get; set; }
                          #endif
                          #if NET10_0
                              public int Net10Value { get; set; }
                          #endif
                          }
                          """);

            await File.WriteAllTextAsync(
                path: Path.Combine(path1: midDirectory, path2: "Mid.csproj"),
                contents: """
                          <Project Sdk="Microsoft.NET.Sdk">
                            <PropertyGroup>
                              <TargetFramework>netstandard2.0</TargetFramework>
                            </PropertyGroup>
                            <ItemGroup>
                              <ProjectReference Include="..\Leaf\Leaf.csproj" />
                            </ItemGroup>
                          </Project>
                          """);
            await File.WriteAllTextAsync(
                path: Path.Combine(path1: midDirectory, path2: "MidModel.cs"),
                contents: """
                          namespace Mid;

                          public sealed class MidModel
                          {
                              public Leaf.LeafModel Leaf { get; set; } = new();
                              public int ReadStandard() => Leaf.StandardValue;
                          }
                          """);

            var appProjectPath = Path.Combine(path1: appDirectory, path2: "App.csproj");
            await File.WriteAllTextAsync(
                path: appProjectPath,
                contents: """
                          <Project Sdk="Microsoft.NET.Sdk">
                            <PropertyGroup>
                              <TargetFramework>net10.0</TargetFramework>
                            </PropertyGroup>
                            <ItemGroup>
                              <ProjectReference Include="..\Leaf\Leaf.csproj" />
                              <ProjectReference Include="..\Mid\Mid.csproj" />
                            </ItemGroup>
                          </Project>
                          """);
            await File.WriteAllTextAsync(
                path: Path.Combine(path1: appDirectory, path2: "AppModel.cs"),
                contents: """
                          namespace App;

                          public sealed class AppModel
                          {
                              public Mid.MidModel Mid { get; set; } = new();
                              public Leaf.LeafModel DirectLeaf { get; set; } = new();
                              public int ReadNet10() => DirectLeaf.Net10Value;
                          }
                          """);

            var provider = new CSharpProjectMetadataProvider();

            var metadata = await provider.GetMetadataAsync(
                project: new ProjectContext(ProjectPath: appProjectPath, WorkspacePath: directory, TargetFramework: "net10.0"),
                cancellationToken: CancellationToken.None);

            metadata.Diagnostics.Should().BeEmpty();
            metadata.Types.Should().Contain(type => type.FullName == "App.AppModel");
            metadata.Types.Should().Contain(type => type.FullName == "Mid.MidModel");
            metadata.Types.Should().Contain(type => type.FullName == "Leaf.LeafModel");
        }
        finally
        {
            await DeleteDirectoryWithRetryAsync(directory: directory);
        }
    }

    [Fact]
    public async Task GetMetadataRunsSourceGeneratorsBeforeCollectingDiagnostics()
    {
        var directory = CreateProjectDirectory();
        try
        {
            var projectPath = Path.Combine(path1: directory, path2: "Sample.csproj");
            await File.WriteAllTextAsync(
                path: projectPath,
                contents: """
                          <Project Sdk="Microsoft.NET.Sdk">
                            <PropertyGroup>
                              <TargetFramework>net10.0</TargetFramework>
                              <Nullable>enable</Nullable>
                              <ImplicitUsings>enable</ImplicitUsings>
                            </PropertyGroup>
                          </Project>
                          """);
            await File.WriteAllTextAsync(
                path: Path.Combine(path1: directory, path2: "Validator.cs"),
                contents: """
                          using System.Text.RegularExpressions;

                          namespace Sample;

                          public partial class Validator
                          {
                              [GeneratedRegex(@"\d+")]
                              public static partial Regex Digits();
                          }
                          """);
            await File.WriteAllTextAsync(
                path: Path.Combine(path1: directory, path2: "MyModel.cs"),
                contents: """
                          namespace Sample;

                          public sealed class MyModel
                          {
                              public string Name { get; set; } = string.Empty;
                          }
                          """);
            var provider = new CSharpProjectMetadataProvider();

            var metadata = await provider.GetMetadataAsync(
                project: new ProjectContext(ProjectPath: projectPath, WorkspacePath: directory),
                cancellationToken: CancellationToken.None);

            metadata.Diagnostics.Should().BeEmpty();
            metadata.Types.Should().Contain(type => type.FullName == "Sample.MyModel");
            metadata.Types.Should().Contain(type => type.FullName == "Sample.Validator");
        }
        finally
        {
            await DeleteDirectoryWithRetryAsync(directory: directory);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetMetadataTruncatesCircularEnumerableTypeReferences(bool generic)
    {
        var directory = CreateProjectDirectory();
        try
        {
            var arity = generic ? 1 : 0;
            var typeParameters = generic ? "<T>" : string.Empty;
            var typeArguments = generic ? "<int>" : string.Empty;
            var projectPath = Path.Combine(path1: directory, path2: "Sample.csproj");
            await File.WriteAllTextAsync(
                path: projectPath,
                contents: """
                          <Project Sdk="Microsoft.NET.Sdk">
                            <PropertyGroup>
                              <TargetFramework>net10.0</TargetFramework>
                              <Nullable>enable</Nullable>
                              <ImplicitUsings>enable</ImplicitUsings>
                            </PropertyGroup>
                          </Project>
                          """);
            await File.WriteAllTextAsync(
                path: Path.Combine(path1: directory, path2: "Models.cs"),
                contents: $$"""
                          using System.Collections;
                          using System.Collections.Generic;

                          namespace Sample;

                          public sealed class SelfEnumerable{{typeParameters}} : IEnumerable<SelfEnumerable{{typeParameters}}>
                          {
                              public IEnumerator<SelfEnumerable{{typeParameters}}> GetEnumerator() => throw new System.NotImplementedException();

                              IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
                          }

                          public sealed class Holder
                          {
                              public SelfEnumerable{{typeArguments}} Property { get; init; } = new();

                              public SelfEnumerable{{typeArguments}} Field = new();

                              public SelfEnumerable{{typeArguments}} Create() => new();

                              public void Handle(SelfEnumerable{{typeArguments}} parameter)
                              {
                              }
                          }
                          """);
            var provider = new CSharpProjectMetadataProvider();

            var metadata = await provider.GetMetadataAsync(
                project: new ProjectContext(ProjectPath: projectPath, WorkspacePath: directory),
                cancellationToken: CancellationToken.None);

            metadata.Diagnostics.Should().BeEmpty();
            var holder = metadata.Types.Should().ContainSingle(type => type.Name == "Holder").Which;
            var property = holder.Properties.Should().ContainSingle(item => item.Name == "Property").Which;
            VerifyTruncatedSelfEnumerable(type: property.Type, arity: arity);
            var field = holder.Fields.Should().ContainSingle(item => item.Name == "Field").Which;
            VerifyTruncatedSelfEnumerable(type: field.Type, arity: arity);
            var create = holder.Methods.Should().ContainSingle(item => item.Name == "Create").Which;
            VerifyTruncatedSelfEnumerable(type: create.ReturnType, arity: arity);
            var handle = holder.Methods.Should().ContainSingle(item => item.Name == "Handle").Which;
            var parameter = handle.Parameters.Should().ContainSingle(item => item.Name == "parameter").Which;
            VerifyTruncatedSelfEnumerable(type: parameter.Type, arity: arity);
        }
        finally
        {
            await DeleteDirectoryWithRetryAsync(directory: directory);
        }

        static void VerifyTruncatedSelfEnumerable(TypeMetadataReference type, int arity)
        {
            type.Name.Should().Be("SelfEnumerable");
            type.Arity.Should().Be(arity);
            type.TypeArguments.Should().HaveCount(arity);
            type.IsCollection.Should().BeTrue();
            var enumerable = type.Interfaces.Should().ContainSingle(reference => reference.FullName == "System.Collections.Generic.IEnumerable").Which;
            var enumerableElement = enumerable.TypeArguments.Should().ContainSingle().Which;
            enumerableElement.Name.Should().Be("SelfEnumerable");
            enumerableElement.Arity.Should().Be(arity);
            enumerableElement.TypeArguments.Should().HaveCount(arity);
            type.ElementType.Should().NotBeNull();
            type.ElementType.Name.Should().Be("SelfEnumerable");
            type.ElementType.Arity.Should().Be(arity);
            type.ElementType.TypeArguments.Should().BeEmpty();
            type.ElementType.IsCollection.Should().BeFalse();
            type.ElementType.ElementType.Should().BeNull();
            var recursiveElement = type.ElementType;
            for (var depth = 0; depth < 5; depth++)
            {
                var recursiveEnumerable = recursiveElement.Interfaces.Should().ContainSingle(reference => reference.FullName == "System.Collections.Generic.IEnumerable").Which;
                recursiveElement = recursiveEnumerable.TypeArguments.Should().ContainSingle().Which;
                recursiveElement.Name.Should().Be("SelfEnumerable");
                recursiveElement.Arity.Should().Be(arity);
                recursiveElement.TypeArguments.Should().HaveCount(arity);
            }
        }
    }

    [Fact]
    public async Task GetMetadataPreservesConstructedContainingTypesForExternalNestedReferences()
    {
        var directory = CreateProjectDirectory();
        try
        {
            EmitAssembly(
                path: Path.Combine(path1: directory, path2: "ExternalLibrary.dll"),
                assemblyName: "ExternalLibrary",
                source: """
                        using System.Collections;
                        using System.Collections.Generic;

                        namespace External;

                        public interface IContract<T>
                        {
                        }

                        public sealed class Outer<T>
                        {
                            public sealed class Inner : IContract<T>, IEnumerable<Inner>
                            {
                                public IEnumerator<Inner> GetEnumerator() => throw new System.NotImplementedException();

                                IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
                            }
                        }
                        """);
            var projectPath = Path.Combine(path1: directory, path2: "Sample.csproj");
            await File.WriteAllTextAsync(
                path: projectPath,
                contents: """
                          <Project Sdk="Microsoft.NET.Sdk">
                            <PropertyGroup>
                              <TargetFramework>net10.0</TargetFramework>
                              <Nullable>enable</Nullable>
                            </PropertyGroup>
                            <ItemGroup>
                              <Reference Include="ExternalLibrary">
                                <HintPath>ExternalLibrary.dll</HintPath>
                              </Reference>
                            </ItemGroup>
                          </Project>
                          """);
            await File.WriteAllTextAsync(
                path: Path.Combine(path1: directory, path2: "Models.cs"),
                contents: """
                          namespace Sample;

                          public sealed class A
                          {
                          }

                          public sealed class B
                          {
                          }

                          public sealed class Holder
                          {
                              public System.Tuple<External.Outer<A>.Inner, External.Outer<B>.Inner> Pair { get; set; } = null!;
                          }
                          """);
            var provider = new CSharpProjectMetadataProvider();

            var metadata = await provider.GetMetadataAsync(
                project: new ProjectContext(ProjectPath: projectPath, WorkspacePath: directory),
                cancellationToken: CancellationToken.None);

            metadata.Diagnostics.Should().BeEmpty();
            metadata.Types.Should().NotContain(type => type.Namespace == "External");
            var holder = metadata.Types.Should().ContainSingle(type => type.Name == "Holder").Which;
            var pair = holder.Properties.Should().ContainSingle(property => property.Name == "Pair").Which;
            pair.Type.TypeArguments.Should().HaveCount(2);
            for (var index = 0; index < pair.Type.TypeArguments.Count; index++)
            {
                var type = pair.Type.TypeArguments[index];
                var expectedArgument = index == 0 ? "A" : "B";
                VerifyContainingType(type: type, expectedArgument: expectedArgument);
                var element = type.ElementType;
                element.Should().NotBeNull();
                element.TypeArguments.Should().BeEmpty();
                VerifyContainingType(type: element, expectedArgument: expectedArgument);
                for (var depth = 0; depth < 5; depth++)
                {
                    var enumerable = type.Interfaces.Should().ContainSingle(reference => reference.FullName == "System.Collections.Generic.IEnumerable").Which;
                    type = enumerable.TypeArguments.Should().ContainSingle().Which;
                    VerifyContainingType(type: type, expectedArgument: expectedArgument);
                }
            }
        }
        finally
        {
            await DeleteDirectoryWithRetryAsync(directory: directory);
        }

        static void VerifyContainingType(TypeMetadataReference type, string expectedArgument)
        {
            type.FullName.Should().Be("External.Outer.Inner");
            type.Arity.Should().Be(0);
            type.TypeArguments.Should().BeEmpty();
            var containing = type.ContainingType;
            containing.Should().NotBeNull();
            containing.FullName.Should().Be("External.Outer");
            containing.AssemblyName.Should().Be("ExternalLibrary");
            containing.Arity.Should().Be(1);
            containing.TypeArguments.Should().ContainSingle().Which.Name.Should().Be(expectedArgument);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetMetadataDoesNotExpandExternalContainingTypeCollections(bool expanding)
    {
        var directory = CreateProjectDirectory();
        try
        {
            var elementType = expanding ? "Outer<T[]>" : "T";
            EmitAssembly(
                path: Path.Combine(path1: directory, path2: "ExternalLibrary.dll"),
                assemblyName: "ExternalLibrary",
                source: $$"""
                          using System.Collections;
                          using System.Collections.Generic;

                          namespace External;

                          public sealed class Outer<T> : IEnumerable<{{elementType}}>
                          {
                              public IEnumerator<{{elementType}}> GetEnumerator() => throw new System.NotImplementedException();

                              IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

                              public sealed class Inner
                              {
                              }

                              public sealed class Middle<TItem>
                              {
                                  public sealed class Inner
                                  {
                                  }
                              }
                          }
                          """);
            var projectPath = Path.Combine(path1: directory, path2: "Sample.csproj");
            await File.WriteAllTextAsync(
                path: projectPath,
                contents: """
                          <Project Sdk="Microsoft.NET.Sdk">
                            <PropertyGroup>
                              <TargetFramework>net10.0</TargetFramework>
                              <Nullable>enable</Nullable>
                            </PropertyGroup>
                            <ItemGroup>
                              <Reference Include="ExternalLibrary">
                                <HintPath>ExternalLibrary.dll</HintPath>
                              </Reference>
                            </ItemGroup>
                          </Project>
                          """);
            await File.WriteAllTextAsync(
                path: Path.Combine(path1: directory, path2: "Models.cs"),
                contents: """
                          namespace Sample;

                          public sealed class Payload
                          {
                          }

                          public sealed class Holder
                          {
                              public External.Outer<int>.Inner Value { get; set; } = null!;
                              public External.Outer<Payload[]>.Inner ArrayArgument { get; set; } = null!;
                              public External.Outer<External.Outer<Payload>>.Inner NestedArgument { get; set; } = null!;
                              public External.Outer<int>.Middle<Payload[]>.Inner NestedContainer { get; set; } = null!;
                          }
                          """);
            var provider = new CSharpProjectMetadataProvider();

            var metadata = await provider.GetMetadataAsync(
                project: new ProjectContext(ProjectPath: projectPath, WorkspacePath: directory),
                cancellationToken: CancellationToken.None);

            metadata.Diagnostics.Should().BeEmpty();
            var holder = metadata.Types.Should().ContainSingle(type => type.Name == "Holder").Which;
            var value = holder.Properties.Should().ContainSingle(property => property.Name == "Value").Which;
            value.Type.FullName.Should().Be("External.Outer.Inner");
            value.Type.Arity.Should().Be(0);
            value.Type.TypeArguments.Should().BeEmpty();
            var containing = value.Type.ContainingType;
            containing.Should().NotBeNull();
            VerifyContainer(type: containing, fullName: "External.Outer");
            containing.TypeArguments.Should().ContainSingle().Which.FullName.Should().Be("System.Int32");

            var arrayArgument = holder.Properties.Should().ContainSingle(property => property.Name == "ArrayArgument").Which;
            var array = arrayArgument.Type.ContainingType!.TypeArguments.Should().ContainSingle().Which;
            VerifyArrayArgument(type: array);

            var nestedArgument = holder.Properties.Should().ContainSingle(property => property.Name == "NestedArgument").Which;
            var argument = nestedArgument.Type.ContainingType!.TypeArguments.Should().ContainSingle().Which;
            VerifyContainer(type: argument, fullName: "External.Outer");
            argument.TypeArguments.Should().ContainSingle().Which.FullName.Should().Be("Sample.Payload");

            var nestedContainer = holder.Properties.Should().ContainSingle(property => property.Name == "NestedContainer").Which;
            var middle = nestedContainer.Type.ContainingType;
            middle.Should().NotBeNull();
            VerifyContainer(type: middle, fullName: "External.Outer.Middle");
            VerifyArrayArgument(type: middle.TypeArguments.Should().ContainSingle().Which);
            middle.ContainingType.Should().NotBeNull();
            VerifyContainer(type: middle.ContainingType, fullName: "External.Outer");
            middle.ContainingType.TypeArguments.Should().ContainSingle().Which.FullName.Should().Be("System.Int32");
        }
        finally
        {
            await DeleteDirectoryWithRetryAsync(directory: directory);
        }

        static void VerifyContainer(TypeMetadataReference type, string fullName)
        {
            type.FullName.Should().Be(fullName);
            type.AssemblyName.Should().Be("ExternalLibrary");
            type.Arity.Should().Be(1);
            type.IsCollection.Should().BeFalse();
            type.ElementType.Should().BeNull();
            type.Interfaces.Should().BeEmpty();
        }

        static void VerifyArrayArgument(TypeMetadataReference type)
        {
            type.IsCollection.Should().BeTrue();
            type.ElementType.Should().NotBeNull();
            type.ElementType.FullName.Should().Be("Sample.Payload");
        }
    }

    [Fact]
    public async Task GetMetadataExtractsPropertyAndFieldInitializerValues()
    {
        var directory = CreateProjectDirectory();
        try
        {
            var projectPath = Path.Combine(path1: directory, path2: "Sample.csproj");
            await File.WriteAllTextAsync(
                path: projectPath,
                contents: """
                          <Project Sdk="Microsoft.NET.Sdk">
                            <PropertyGroup>
                              <TargetFramework>net10.0</TargetFramework>
                              <Nullable>enable</Nullable>
                              <ImplicitUsings>enable</ImplicitUsings>
                            </PropertyGroup>
                          </Project>
                          """);
            await File.WriteAllTextAsync(
                path: Path.Combine(path1: directory, path2: "Models.cs"),
                contents: """
                          namespace Sample;

                          public class Holder
                          {
                              public string Type { get; } = "myTestType";

                              public int Count { get; set; } = 5;

                              public string Label = "instance";

                              public string? NoInitializer { get; set; }

                              public string? NullInitializer { get; set; } = null;

                              public string? NullField = null;
                          }
                          """);
            var provider = new CSharpProjectMetadataProvider();

            var metadata = await provider.GetMetadataAsync(
                project: new ProjectContext(ProjectPath: projectPath, WorkspacePath: directory),
                cancellationToken: CancellationToken.None);

            metadata.Diagnostics.Should().BeEmpty();
            var holder = metadata.Types.Should().ContainSingle(type => type.Name == "Holder").Which;
            holder.Properties.Should().ContainSingle(property => property.Name == "Type").Which.Value.Should().Be("myTestType");
            holder.Properties.Should().ContainSingle(property => property.Name == "Count").Which.Value.Should().Be("5");
            holder.Properties.Should().ContainSingle(property => property.Name == "NoInitializer").Which.Value.Should().BeNull();
            holder.Properties.Should().ContainSingle(property => property.Name == "NullInitializer").Which.Value.Should().Be("null");
            holder.Fields.Should().ContainSingle(field => field.Name == "Label").Which.Value.Should().Be("instance");
            holder.Fields.Should().ContainSingle(field => field.Name == "NullField").Which.Value.Should().Be("null");
        }
        finally
        {
            await DeleteDirectoryWithRetryAsync(directory: directory);
        }
    }

    [Fact]
    public async Task GetMetadataHandlesDuplicateAnalyzerAssemblyIdentities()
    {
        var directory = CreateProjectDirectory();
        try
        {
            var firstAnalyzerPath = Path.Combine(path1: directory, path2: "first", path3: "DuplicateGenerator.dll");
            var secondAnalyzerPath = Path.Combine(path1: directory, path2: "second", path3: "DuplicateGenerator.dll");
            Directory.CreateDirectory(path: Path.GetDirectoryName(path: firstAnalyzerPath)!);
            Directory.CreateDirectory(path: Path.GetDirectoryName(path: secondAnalyzerPath)!);
            EmitSourceGeneratorAssembly(path: firstAnalyzerPath);
            File.Copy(sourceFileName: firstAnalyzerPath, destFileName: secondAnalyzerPath);

            var projectPath = Path.Combine(path1: directory, path2: "Sample.csproj");
            await File.WriteAllTextAsync(
                path: projectPath,
                contents: $$"""
                          <Project Sdk="Microsoft.NET.Sdk">
                            <PropertyGroup>
                              <TargetFramework>net10.0</TargetFramework>
                            </PropertyGroup>
                            <ItemGroup>
                              <Analyzer Include="{{firstAnalyzerPath}}" />
                              <Analyzer Include="{{secondAnalyzerPath}}" />
                            </ItemGroup>
                          </Project>
                          """);
            await File.WriteAllTextAsync(
                path: Path.Combine(path1: directory, path2: "Model.cs"),
                contents: "namespace Sample; public sealed class Model { public string Name { get; set; } = string.Empty; }");
            var provider = new CSharpProjectMetadataProvider();

            var metadata = await provider.GetMetadataAsync(
                project: new ProjectContext(ProjectPath: projectPath, WorkspacePath: directory),
                cancellationToken: CancellationToken.None);

            metadata.Diagnostics.Should().NotContain(diagnostic => diagnostic.Message.Contains(value: "already loaded", comparisonType: StringComparison.OrdinalIgnoreCase));
            metadata.Types.Should().ContainSingle(type => type.Name == "Model");
            ForceGarbageCollection();
        }
        finally
        {
            await DeleteDirectoryWithRetryAsync(directory: directory);
        }
    }

    [Fact]
    public async Task GetMetadataReusesCacheAndRebuildsFromSourcesOnDirtyPath()
    {
        var directory = CreateProjectDirectory();
        try
        {
            CSharpProjectMetadataProvider.ClearCachesForTests();
            MetadataCacheInvalidation.Reset();
            MetadataCacheInvalidation.EnableTracking();

            var projectPath = Path.Combine(path1: directory, path2: "Sample.csproj");
            await File.WriteAllTextAsync(
                path: projectPath,
                contents: """
                          <Project Sdk="Microsoft.NET.Sdk">
                            <PropertyGroup>
                              <TargetFramework>net10.0</TargetFramework>
                              <Nullable>enable</Nullable>
                              <ImplicitUsings>enable</ImplicitUsings>
                            </PropertyGroup>
                          </Project>
                          """);
            var modelsPath = Path.Combine(path1: directory, path2: "Models.cs");
            var servicesPath = Path.Combine(path1: directory, path2: "Services.cs");
            await File.WriteAllTextAsync(
                path: modelsPath,
                contents: """
                          namespace Sample;

                          public sealed class User
                          {
                              public string Name { get; init; } = "";
                          }
                          """);
            await File.WriteAllTextAsync(
                path: servicesPath,
                contents: """
                          namespace Sample;

                          public sealed class UserService
                          {
                              public User GetUser() => new();
                          }
                          """);

            var provider = new CSharpProjectMetadataProvider();
            var projectContext = new ProjectContext(ProjectPath: projectPath, WorkspacePath: directory);

            var firstMetadata = await provider.GetMetadataAsync(project: projectContext, cancellationToken: CancellationToken.None);
            firstMetadata.Diagnostics.Should().NotContain(diagnostic => diagnostic.Severity == Typewriter.Abstractions.DiagnosticSeverity.Error);
            firstMetadata.Types.Should().Contain(type => type.Name == "User");
            firstMetadata.Types.Should().Contain(type => type.Name == "UserService");
            CSharpProjectMetadataProvider.GetLastCacheOutcomeForTests(projectPath: projectPath).Should().Be("miss");
            var modelsParseCountAfterFirst = CSharpProjectMetadataProvider.GetSourceParseCountForTests(path: modelsPath);
            var servicesParseCountAfterFirst = CSharpProjectMetadataProvider.GetSourceParseCountForTests(path: servicesPath);
            modelsParseCountAfterFirst.Should().BePositive();
            servicesParseCountAfterFirst.Should().BePositive();

            var secondMetadata = await provider.GetMetadataAsync(project: projectContext, cancellationToken: CancellationToken.None);
            secondMetadata.Types.Should().HaveCount(expected: firstMetadata.Types.Count);
            CSharpProjectMetadataProvider.GetLastCacheOutcomeForTests(projectPath: projectPath).Should().Be("hit-dirty-validated");
            CSharpProjectMetadataProvider.GetSourceParseCountForTests(path: modelsPath).Should().Be(modelsParseCountAfterFirst);
            CSharpProjectMetadataProvider.GetSourceParseCountForTests(path: servicesPath).Should().Be(servicesParseCountAfterFirst);

            await File.WriteAllTextAsync(
                path: modelsPath,
                contents: """
                          namespace Sample;

                          public sealed class User
                          {
                              public string Name { get; init; } = "";
                              public string Email { get; init; } = "";
                          }
                          """);
            MetadataCacheInvalidation.MarkDirty(fullPath: modelsPath);

            var thirdMetadata = await provider.GetMetadataAsync(project: projectContext, cancellationToken: CancellationToken.None);
            thirdMetadata.Diagnostics.Should().NotContain(diagnostic => diagnostic.Severity == Typewriter.Abstractions.DiagnosticSeverity.Error);
            var user = thirdMetadata.Types.Should().ContainSingle(type => type.Name == "User").Which;
            user.Properties.Should().Contain(property => property.Name == "Email");
            CSharpProjectMetadataProvider.GetLastCacheOutcomeForTests(projectPath: projectPath).Should().Be("source-rebuild");
            CSharpProjectMetadataProvider.GetSourceParseCountForTests(path: modelsPath).Should().BeGreaterThan(expected: modelsParseCountAfterFirst);
            CSharpProjectMetadataProvider.GetSourceParseCountForTests(path: servicesPath).Should().Be(servicesParseCountAfterFirst);
        }
        finally
        {
            MetadataCacheInvalidation.Reset();
            CSharpProjectMetadataProvider.ClearCachesForTests();
            await DeleteDirectoryWithRetryAsync(directory: directory);
        }
    }

    [Fact]
    public async Task GetMetadataPopulatesFileLocationsOnTypeReferencesIssue132()
    {
        var directory = CreateProjectDirectory();
        try
        {
            var projectPath = Path.Combine(path1: directory, path2: "Sample.csproj");
            var requestsDirectory = Path.Combine(path1: directory, path2: "Requests");
            var modelsDirectory = Path.Combine(path1: directory, path2: "Models");
            Directory.CreateDirectory(path: requestsDirectory);
            Directory.CreateDirectory(path: modelsDirectory);

            var requestPath = Path.GetFullPath(path: Path.Combine(path1: requestsDirectory, path2: "CreateOrderRequest.cs"));
            var statusPath = Path.GetFullPath(path: Path.Combine(path1: requestsDirectory, path2: "OrderStatus.cs"));
            var modelPath = Path.GetFullPath(path: Path.Combine(path1: modelsDirectory, path2: "OrderModel.cs"));

            await File.WriteAllTextAsync(
                path: projectPath,
                contents: """
                          <Project Sdk="Microsoft.NET.Sdk">
                            <PropertyGroup>
                              <TargetFramework>net10.0</TargetFramework>
                              <Nullable>enable</Nullable>
                              <ImplicitUsings>enable</ImplicitUsings>
                            </PropertyGroup>
                          </Project>
                          """);
            await File.WriteAllTextAsync(
                path: requestPath,
                contents: """
                          namespace Sample.Requests;

                          public class CreateOrderRequest
                          {
                              public string CustomerId { get; set; } = string.Empty;
                          }

                          public class PagedResponse<T>
                          {
                              public IReadOnlyList<T> Items { get; set; } = [];
                          }
                          """);
            await File.WriteAllTextAsync(
                path: statusPath,
                contents: """
                          namespace Sample.Requests;

                          public enum OrderStatus
                          {
                              Pending = 0,
                              Completed = 1,
                          }

                          public struct OrderAmount
                          {
                              public decimal Value { get; set; }
                          }
                          """);
            await File.WriteAllTextAsync(
                path: modelPath,
                contents: """
                          using Sample.Requests;

                          namespace Sample.Models;

                          public class OrderModel
                          {
                              public CreateOrderRequest Request { get; set; } = new();
                              public PagedResponse<CreateOrderRequest> Response { get; set; } = new();
                              public IReadOnlyList<CreateOrderRequest> Requests { get; set; } = [];
                              public OrderStatus? Status { get; set; }
                              public OrderAmount? Amount { get; set; }
                              public string Name { get; set; } = string.Empty;
                          }
                          """);

            var provider = new CSharpProjectMetadataProvider();
            var metadata = await provider.GetMetadataAsync(
                project: new ProjectContext(ProjectPath: projectPath, WorkspacePath: directory),
                cancellationToken: CancellationToken.None);

            metadata.Diagnostics.Should().NotContain(diagnostic => diagnostic.Severity == Typewriter.Abstractions.DiagnosticSeverity.Error);
            var orderModel = metadata.Types.Should().ContainSingle(type => type.Name == "OrderModel").Which;
            orderModel.FileLocations.Should().Equal(modelPath);

            var requestProperty = orderModel.Properties.Single(predicate: p => p.Name == "Request");
            requestProperty.Type.FileLocations.Should().Equal(requestPath);

            var responseProperty = orderModel.Properties.Single(predicate: p => p.Name == "Response");
            responseProperty.Type.FileLocations.Should().Equal(requestPath);
            responseProperty.Type.TypeArguments.Should().ContainSingle().Which.FileLocations.Should().Equal(requestPath);

            var requestsProperty = orderModel.Properties.Single(predicate: p => p.Name == "Requests");
            requestsProperty.Type.FileLocations.Should().BeEmpty();
            requestsProperty.Type.ElementType.Should().NotBeNull();
            requestsProperty.Type.ElementType.FileLocations.Should().Equal(requestPath);
            requestsProperty.Type.TypeArguments.Should().ContainSingle().Which.FileLocations.Should().Equal(requestPath);

            var statusProperty = orderModel.Properties.Single(predicate: p => p.Name == "Status");
            statusProperty.Type.FileLocations.Should().Equal(statusPath);

            var amountProperty = orderModel.Properties.Single(predicate: p => p.Name == "Amount");
            amountProperty.Type.FileLocations.Should().Equal(statusPath);

            var nameProperty = orderModel.Properties.Single(predicate: p => p.Name == "Name");
            nameProperty.Type.FileLocations.Should().BeEmpty();
        }
        finally
        {
            await DeleteDirectoryWithRetryAsync(directory: directory);
        }
    }

    [Fact]
    public async Task GetMetadataFormatsEnumAttributeArgumentsAsCSharpEnumExpressionsIssue134()
    {
        var directory = CreateProjectDirectory();
        try
        {
            var projectPath = Path.Combine(path1: directory, path2: "Sample.csproj");
            await File.WriteAllTextAsync(
                path: projectPath,
                contents: """
                          <Project Sdk="Microsoft.NET.Sdk">
                            <PropertyGroup>
                              <TargetFramework>net10.0</TargetFramework>
                              <Nullable>enable</Nullable>
                              <ImplicitUsings>enable</ImplicitUsings>
                            </PropertyGroup>
                          </Project>
                          """);
            await File.WriteAllTextAsync(
                path: Path.Combine(path1: directory, path2: "Models.cs"),
                contents: """
                          using System;

                          namespace Sample;

                          public enum TypeScriptEnumValueType
                          {
                              Infer,
                              Self,
                              Number,
                              String,
                              Boolean,
                          }

                          [AttributeUsage(AttributeTargets.Enum, AllowMultiple = true)]
                          public sealed class GenerateTypeScriptEnumAttribute : Attribute
                          {
                              public GenerateTypeScriptEnumAttribute()
                              {
                              }

                              public GenerateTypeScriptEnumAttribute(TypeScriptEnumValueType valueType)
                              {
                                  ValueType = valueType;
                              }

                              public GenerateTypeScriptEnumAttribute(params TypeScriptEnumValueType[] valueTypes)
                              {
                              }

                              public TypeScriptEnumValueType ValueType { get; set; }
                          }

                          [AttributeUsage(AttributeTargets.Enum, AllowMultiple = true)]
                          public sealed class DataAttribute(params object[] values) : Attribute
                          {
                              public string? Label { get; set; }
                          }

                          [GenerateTypeScriptEnum(ValueType = TypeScriptEnumValueType.String)]
                          [GenerateTypeScriptEnum(TypeScriptEnumValueType.Number)]
                          [GenerateTypeScriptEnum(TypeScriptEnumValueType.Number, TypeScriptEnumValueType.String)]
                          [Data(TypeScriptEnumValueType.String, "true", "null", "123", Label = "x")]
                          public enum Suffix
                          {
                              None = 0,
                              First = 1,
                          }
                          """);

            var provider = new CSharpProjectMetadataProvider();
            var metadata = await provider.GetMetadataAsync(
                project: new ProjectContext(ProjectPath: projectPath, WorkspacePath: directory),
                cancellationToken: CancellationToken.None);

            metadata.Diagnostics.Should().NotContain(diagnostic => diagnostic.Severity == Typewriter.Abstractions.DiagnosticSeverity.Error);
            var suffix = metadata.Types.Should().ContainSingle(type => type.Name == "Suffix").Which;
            var attributes = suffix.Attributes.Where(predicate: attribute => attribute.Name == "GenerateTypeScriptEnum").ToArray();
            attributes.Should().HaveCount(expected: 3);

            var namedArg = attributes[0].Arguments.Should().ContainSingle().Which;
            namedArg.Name.Should().Be("ValueType");
            namedArg.Value.Should().Be("Sample.TypeScriptEnumValueType.String");
            namedArg.Type.Should().NotBeNull();
            namedArg.Type.IsEnum.Should().BeTrue();

            var positionalArg = attributes[1].Arguments.Should().ContainSingle().Which;
            positionalArg.Name.Should().BeNull();
            positionalArg.Value.Should().Be("Sample.TypeScriptEnumValueType.Number");
            positionalArg.Type.Should().NotBeNull();
            positionalArg.Type.IsEnum.Should().BeTrue();

            var arrayArg = attributes[2].Arguments.Should().ContainSingle().Which;
            arrayArg.Name.Should().BeNull();
            arrayArg.Value.Should().Be("Sample.TypeScriptEnumValueType.Number, Sample.TypeScriptEnumValueType.String");
            arrayArg.Type.Should().NotBeNull();
            arrayArg.Type.ElementType.Should().NotBeNull();
            arrayArg.Type.ElementType.IsEnum.Should().BeTrue();
            arrayArg.Elements.Should().HaveCount(expected: 2);
            var firstArrayElement = arrayArg.Elements[0];
            firstArrayElement.Value.Should().Be("Sample.TypeScriptEnumValueType.Number");
            firstArrayElement.Type.Should().NotBeNull();
            firstArrayElement.Type.IsEnum.Should().BeTrue();

            var dataAttribute = suffix.Attributes.Should().ContainSingle(attribute => attribute.Name == "Data").Which;
            dataAttribute.Arguments.Should().HaveCount(expected: 2);
            var boxedArrayArg = dataAttribute.Arguments[0];
            boxedArrayArg.Type.Should().NotBeNull();
            boxedArrayArg.Type.ElementType.Should().NotBeNull();
            boxedArrayArg.Type.ElementType.FullName.Should().Be("System.Object");
            boxedArrayArg.Elements.Should().HaveCount(expected: 4);
            var boxedEnumElement = boxedArrayArg.Elements[0];
            boxedEnumElement.Value.Should().Be("Sample.TypeScriptEnumValueType.String");
            boxedEnumElement.Type.Should().NotBeNull();
            boxedEnumElement.Type.IsEnum.Should().BeTrue();
            var boxedStringElement = boxedArrayArg.Elements[1];
            boxedStringElement.Value.Should().Be("true");
            boxedStringElement.Type.Should().NotBeNull();
            boxedStringElement.Type.FullName.Should().Be("System.String");
        }
        finally
        {
            await DeleteDirectoryWithRetryAsync(directory: directory);
        }
    }

    [Fact]
    public async Task GetMetadataExtractsStandaloneSourceGeneratedTypesIntoReferencedTypesAcrossProjectReferencesIssue146()
    {
        var directory = CreateProjectDirectory();
        try
        {
            var generatorPath = Path.Combine(path1: directory, path2: "generators", path3: "StandaloneDtoGenerator.dll");
            Directory.CreateDirectory(path: Path.GetDirectoryName(path: generatorPath)!);
            EmitAssembly(
                path: generatorPath,
                assemblyName: "StandaloneDtoGenerator",
                source: """"
                        using Microsoft.CodeAnalysis;

                        [Generator]
                        public sealed class StandaloneDtoGenerator : IIncrementalGenerator
                        {
                            public void Initialize(IncrementalGeneratorInitializationContext context)
                            {
                                context.RegisterPostInitializationOutput(static ctx =>
                                {
                                    ctx.AddSource(
                                        hintName: "GeneratedFilter.g.cs",
                                        source: """
                                                namespace GeneratedContracts;

                                                public class BaseGeneratedFilter
                                                {
                                                    public int PageIndex { get; set; }
                                                }

                                                public sealed class GeneratedCustomerFilter : BaseGeneratedFilter
                                                {
                                                    public string SearchTerm = string.Empty;

                                                    public bool OnlyActive { get; set; }
                                                }
                                                """);
                                });
                            }
                        }
                        """");

            var contractsDir = Path.Combine(path1: directory, path2: "Contracts");
            var apiDir = Path.Combine(path1: directory, path2: "Api");
            Directory.CreateDirectory(path: contractsDir);
            Directory.CreateDirectory(path: apiDir);

            var contractsProjectPath = Path.Combine(path1: contractsDir, path2: "Contracts.csproj");
            await File.WriteAllTextAsync(
                path: contractsProjectPath,
                contents: $$"""
                          <Project Sdk="Microsoft.NET.Sdk">
                            <PropertyGroup>
                              <TargetFramework>net10.0</TargetFramework>
                              <Nullable>enable</Nullable>
                              <ImplicitUsings>enable</ImplicitUsings>
                              <UseSharedCompilation>false</UseSharedCompilation>
                            </PropertyGroup>
                            <ItemGroup>
                              <Analyzer Include="{{generatorPath}}" />
                            </ItemGroup>
                          </Project>
                          """);
            await File.WriteAllTextAsync(
                path: Path.Combine(path1: contractsDir, path2: "ContractMarker.cs"),
                contents: "namespace Contracts; public sealed class ContractMarker { public string Tag { get; set; } = string.Empty; }");

            var apiProjectPath = Path.Combine(path1: apiDir, path2: "Api.csproj");
            await File.WriteAllTextAsync(
                path: apiProjectPath,
                contents: """
                          <Project Sdk="Microsoft.NET.Sdk">
                            <PropertyGroup>
                              <TargetFramework>net10.0</TargetFramework>
                              <Nullable>enable</Nullable>
                              <ImplicitUsings>enable</ImplicitUsings>
                              <UseSharedCompilation>false</UseSharedCompilation>
                            </PropertyGroup>
                            <ItemGroup>
                              <ProjectReference Include="..\Contracts\Contracts.csproj" />
                            </ItemGroup>
                          </Project>
                          """);
            await File.WriteAllTextAsync(
                path: Path.Combine(path1: apiDir, path2: "CustomersController.cs"),
                contents: """
                          using GeneratedContracts;

                          namespace Api;

                          public sealed class CustomersController
                          {
                              public void Search(GeneratedCustomerFilter filter)
                              {
                              }
                          }
                          """);

            var provider = new CSharpProjectMetadataProvider();
            var metadata = await provider.GetMetadataAsync(
                project: new ProjectContext(ProjectPath: apiProjectPath, WorkspacePath: directory),
                cancellationToken: CancellationToken.None);

            metadata.Diagnostics.Should().BeEmpty();
            metadata.Types.Select(selector: type => type.FullName)
                .Should().Contain(["Api.CustomersController", "Contracts.ContractMarker"])
                .And.NotContain("GeneratedContracts.GeneratedCustomerFilter");
            metadata.SourceFiles.Select(selector: file => file.Path)
                .Should().NotContain(path => path.EndsWith(value: "GeneratedFilter.g.cs", comparisonType: StringComparison.OrdinalIgnoreCase));

            var generatedFilter = metadata.ReferencedTypes.Should().ContainSingle(
                predicate: type => type.FullName == "GeneratedContracts.GeneratedCustomerFilter").Which;
            generatedFilter.Properties.Should().ContainSingle(property => property.Name == "OnlyActive");
            generatedFilter.Fields.Should().ContainSingle(field => field.Name == "SearchTerm");
            metadata.ReferencedTypes.Should().ContainSingle(type => type.FullName == "GeneratedContracts.BaseGeneratedFilter");
            ForceGarbageCollection();
        }
        finally
        {
            await DeleteDirectoryWithRetryAsync(directory: directory);
        }
    }

    private static string CreateProjectDirectory()
    {
        var directory = Path.Combine(
            path1: Path.GetTempPath(),
            path2: "Typewriter.Roslyn.Tests",
            path3: Guid.NewGuid().ToString(format: "N"));
        Directory.CreateDirectory(path: directory);
        return directory;
    }

    private static void EmitSourceGeneratorAssembly(string path) =>
        EmitAssembly(
            path: path,
            assemblyName: "DuplicateGenerator",
            source: """
                          using Microsoft.CodeAnalysis;

                          [Generator]
                          public sealed class DuplicateGenerator : ISourceGenerator
                          {
                              public void Initialize(GeneratorInitializationContext context)
                              {
                              }

                              public void Execute(GeneratorExecutionContext context)
                              {
                              }
                          }
                          """);

    private static void EmitAssembly(string path, string assemblyName, string source)
    {
        var compilation = CSharpCompilation.Create(
            assemblyName: assemblyName,
            syntaxTrees: [CSharpSyntaxTree.ParseText(text: source)],
            references: GetCompilationReferences(),
            options: new CSharpCompilationOptions(outputKind: OutputKind.DynamicallyLinkedLibrary));

        using var stream = File.Create(path: path);
        var result = compilation.Emit(peStream: stream);
        result.Success.Should().BeTrue(because: string.Join(separator: Environment.NewLine, values: result.Diagnostics));
    }

    private static IReadOnlyList<MetadataReference> GetCompilationReferences()
    {
        var trustedAssemblies = (string?)AppContext.GetData(name: "TRUSTED_PLATFORM_ASSEMBLIES");
        trustedAssemblies.Should().NotBeNullOrWhiteSpace();
        return trustedAssemblies
            .Split(separator: Path.PathSeparator, options: StringSplitOptions.RemoveEmptyEntries)
            .Append(element: typeof(ISourceGenerator).Assembly.Location)
            .Distinct(comparer: StringComparer.OrdinalIgnoreCase)
            .Select(selector: path => MetadataReference.CreateFromFile(path: path))
            .ToArray();
    }

#pragma warning disable S1215
    private static void ForceGarbageCollection()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }
#pragma warning restore S1215

    private static async Task DeleteDirectoryWithRetryAsync(string directory)
    {
        const int MaxAttempts = 10;

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                if (Directory.Exists(path: directory))
                {
                    Directory.Delete(path: directory, recursive: true);
                }

                return;
            }
            catch (IOException) when (attempt < MaxAttempts)
            {
                await Task.Delay(millisecondsDelay: 100).ConfigureAwait(continueOnCapturedContext: false);
            }
            catch (UnauthorizedAccessException) when (attempt < MaxAttempts)
            {
                await Task.Delay(millisecondsDelay: 100).ConfigureAwait(continueOnCapturedContext: false);
            }
        }
    }
}
