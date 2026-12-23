using AwesomeAssertions;
using Buildalyzer;
using Buildalyzer.Environment;
using Xunit;

namespace Typewriter.Buildalyzer.Tests;

public sealed class BuildEnvironmentCacheTests : IDisposable
{
    private readonly string _directory = Path.Combine(path1: Path.GetTempPath(), path2: "Typewriter.Environments-" + Guid.NewGuid().ToString(format: "N"));
    private readonly BuildEnvironmentCache _environments = new();
    private readonly AnalyzerManager _manager = new();

    public BuildEnvironmentCacheTests()
    {
        Directory.CreateDirectory(path: _directory);
    }

    public void Dispose() => Directory.Delete(path: _directory, recursive: true);

    [Fact]
    public async Task ProjectsWithTheSameTargetFrameworkShareAnEnvironment()
    {
        var first = await GetEnvironmentAsync(name: "First", targetFramework: "net10.0");
        var second = await GetEnvironmentAsync(name: "Second", targetFramework: "net10.0");
        var other = await GetEnvironmentAsync(name: "Other", targetFramework: "netstandard2.0");

        second.Should().BeSameAs(first);
        other.Should().NotBeSameAs(first);
    }

    [Fact]
    public async Task ProjectsWithDifferentGlobalJsonFilesDoNotShareAnEnvironment()
    {
        var first = await GetEnvironmentAsync(name: "First", targetFramework: "net10.0");
        Directory.CreateDirectory(path: Path.Combine(path1: _directory, path2: "Second"));
        await File.WriteAllTextAsync(path: Path.Combine(path1: _directory, path2: "Second", path3: "global.json"), contents: "{}");
        var second = await GetEnvironmentAsync(name: "Second", targetFramework: "net10.0");

        second.Should().NotBeSameAs(first);
    }

    private async Task<BuildEnvironment> GetEnvironmentAsync(string name, string targetFramework)
    {
        Directory.CreateDirectory(path: Path.Combine(path1: _directory, path2: name));
        var projectPath = Path.Combine(path1: _directory, path2: name, path3: name + ".csproj");
        await File.WriteAllTextAsync(
            path: projectPath,
            contents: $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>{targetFramework}</TargetFramework></PropertyGroup></Project>");
        return _environments.GetEnvironment(analyzer: _manager.GetProject(projectFilePath: projectPath), targetFramework: null, options: new EnvironmentOptions());
    }
}
