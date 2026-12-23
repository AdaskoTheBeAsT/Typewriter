using System.Collections.Concurrent;
using AwesomeAssertions;
using Typewriter.Abstractions;
using Typewriter.Buildalyzer;
using Xunit;

namespace Typewriter.Roslyn.Tests;

[Collection("Roslyn metadata cache")]
public sealed class ParallelProjectLoadTests
{
    private const string App = "App";
    private const string Left = "Left";
    private const string Right = "Right";
    private const string Shared = "Shared";

    [Fact]
    public async Task GetMetadataLoadsSiblingReferencesConcurrentlyAndSharedReferencesOnce()
    {
        using var workspace = new DiamondWorkspace();
        await workspace.CreateAsync();

        var metadata = await workspace.Provider.GetMetadataAsync(project: workspace.Context, cancellationToken: CancellationToken.None);

        metadata.Diagnostics.Should().BeEmpty();
        metadata.Types.Select(selector: type => type.Name).Should().BeEquivalentTo(App, Left, Right, Shared);
        workspace.LoadCounts.Values.Should().AllSatisfy(expected: count => count.Should().Be(expected: 1));
        workspace.LoadCounts.Should().HaveCount(expected: 4);
    }

    private sealed class DiamondWorkspace : IProjectWorkspaceLoader, IDisposable
    {
        private readonly string _directory = Path.Combine(path1: Path.GetTempPath(), path2: "Typewriter.Parallel-" + Guid.NewGuid().ToString(format: "N"));
#pragma warning disable IDE0028
        private readonly Dictionary<string, ProjectLoadResult> _projects = new(comparer: StringComparer.OrdinalIgnoreCase);
#pragma warning restore IDE0028
        private readonly TaskCompletionSource _leftStarted = new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _rightStarted = new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

        public DiamondWorkspace()
        {
            CSharpProjectMetadataProvider.ClearCachesForTests();
            Directory.CreateDirectory(path: _directory);
            Context = new ProjectContext(ProjectPath: GetProjectPath(name: App), WorkspacePath: _directory);
            Provider = new CSharpProjectMetadataProvider(projectLoader: this);
        }

        public CSharpProjectMetadataProvider Provider { get; }

        public ProjectContext Context { get; }

        public ConcurrentDictionary<string, int> LoadCounts { get; } = new(comparer: StringComparer.OrdinalIgnoreCase);

        public IProjectWorkspaceLoader CreateSession() => this;

        public async Task CreateAsync()
        {
            await AddProjectAsync(name: Shared, references: []);
            await AddProjectAsync(name: Left, references: [Shared]);
            await AddProjectAsync(name: Right, references: [Shared]);
            await AddProjectAsync(name: App, references: [Left, Right]);
        }

        public async Task<ProjectLoadResult> LoadAsync(ProjectContext project, CancellationToken cancellationToken)
        {
            LoadCounts.AddOrUpdate(key: project.ProjectPath, addValue: 1, updateValueFactory: (_, count) => count + 1);
            var name = Path.GetFileNameWithoutExtension(path: project.ProjectPath);
            if (string.Equals(a: name, b: Left, comparisonType: StringComparison.Ordinal))
            {
                _leftStarted.TrySetResult();
                await _rightStarted.Task.WaitAsync(timeout: TimeSpan.FromSeconds(value: 10), cancellationToken: cancellationToken);
            }
            else if (string.Equals(a: name, b: Right, comparisonType: StringComparison.Ordinal))
            {
                _rightStarted.TrySetResult();
                await _leftStarted.Task.WaitAsync(timeout: TimeSpan.FromSeconds(value: 10), cancellationToken: cancellationToken);
            }

            return _projects[key: project.ProjectPath];
        }

        public void Dispose()
        {
            CSharpProjectMetadataProvider.ClearCachesForTests();
            Directory.Delete(path: _directory, recursive: true);
        }

        private string GetProjectPath(string name) =>
            Path.Combine(path1: _directory, path2: name, path3: name + ".csproj");

        private async Task AddProjectAsync(string name, IReadOnlyList<string> references)
        {
            var projectPath = GetProjectPath(name: name);
            var projectDirectory = Path.GetDirectoryName(path: projectPath)!;
            var sourcePath = Path.Combine(path1: projectDirectory, path2: name + ".cs");
            Directory.CreateDirectory(path: projectDirectory);
            await File.WriteAllTextAsync(path: projectPath, contents: "<Project />");
            await File.WriteAllTextAsync(path: sourcePath, contents: "public class " + name + " { }");
            _projects[key: projectPath] = new ProjectLoadResult(
                ProjectPath: projectPath,
                ProjectDirectory: projectDirectory,
                TargetFramework: "net10.0",
                NullableEnabled: true,
                ImplicitUsingsEnabled: false,
                SourceFiles: [sourcePath],
                PreprocessorSymbols: [],
                GlobalUsings: [],
                ProjectReferences: references.Select(selector: reference => GetProjectPath(name: reference)).ToArray(),
                ReferencePaths: [],
                AnalyzerReferences: [],
                AdditionalFiles: [],
                AnalyzerConfigFiles: [],
                Diagnostics: []);
        }
    }
}
