using System.Collections.Concurrent;
using Buildalyzer;
using Buildalyzer.Environment;

namespace Typewriter.Buildalyzer;

internal sealed class BuildEnvironmentCache
{
    private readonly ConcurrentDictionary<EnvironmentKey, Lazy<BuildEnvironment>> _environments = new();

    public BuildEnvironment GetEnvironment(
        IProjectAnalyzer analyzer,
        string? targetFramework,
        EnvironmentOptions options)
    {
        var projectFile = analyzer.ProjectFile;
        var key = new EnvironmentKey(
            RequiresNetFramework: projectFile.RequiresNetFramework,
            UsesSdk: projectFile.UsesSdk,
            TargetFrameworks: targetFramework ?? string.Join(separator: ';', values: projectFile.TargetFrameworks),
            GlobalJsonPath: FindGlobalJson(projectPath: projectFile.Path));

        // Buildalyzer searches for MSBuild or runs "dotnet --info" for every environment it creates.
        return _environments.GetOrAdd(
            key: key,
            valueFactory: _ => new Lazy<BuildEnvironment>(
                valueFactory: () => analyzer.EnvironmentFactory.GetBuildEnvironment(targetFramework: targetFramework, options: options)!)).Value;
    }

    private static string? FindGlobalJson(string projectPath)
    {
        for (var directory = Path.GetDirectoryName(path: projectPath); !string.IsNullOrEmpty(value: directory); directory = Path.GetDirectoryName(path: directory))
        {
            var path = Path.Combine(path1: directory, path2: "global.json");
            if (File.Exists(path: path))
            {
                return path;
            }
        }

        return null;
    }

    private sealed record EnvironmentKey(
        bool RequiresNetFramework,
        bool UsesSdk,
        string TargetFrameworks,
        string? GlobalJsonPath);
}
