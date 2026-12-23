using Microsoft.Build.Framework;
using Typewriter.Abstractions;

namespace Typewriter.Buildalyzer;

public sealed class MsBuildProjectLoader : IProjectWorkspaceLoader
{
    private const string CreateSatelliteAssembliesDependsOnPropertyName = "CreateSatelliteAssembliesDependsOn";
    private const string PrepareForRunDependsOnPropertyName = "PrepareForRunDependsOn";
    private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;

    IProjectWorkspaceLoader IProjectWorkspaceLoader.CreateSession() => new LoadSession();

    public Task<ProjectLoadResult> LoadAsync(
        ProjectContext project,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(argument: project);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(result: LoadCore(project: project, restore: true, cancellationToken: cancellationToken));
    }

    internal static bool IsInAnyDirectory(
        string path,
        HashSet<string> directories)
    {
        if (directories.Count == 0)
        {
            return false;
        }

        // Probe ancestors instead of scanning every referenced directory per file.
        var directory = path;
        while (!string.IsNullOrEmpty(value: directory))
        {
            if (directories.TryGetValue(equalValue: directory, actualValue: out var root)
                && IsSameOrChildPath(path: path, root: root))
            {
                return true;
            }

            directory = Path.GetDirectoryName(path: directory);
        }

        return false;
    }

    private static ProjectLoadResult LoadCore(
        ProjectContext project,
        bool restore,
        CancellationToken cancellationToken,
        LoadSession? session = null)
    {
        var projectPath = Path.GetFullPath(path: project.ProjectPath);
        if (!File.Exists(path: projectPath))
        {
            return CreateErrorResult(
                projectPath: projectPath,
                message: $"Project file does not exist: {projectPath}.");
        }

        var state = new LoadState(projectPath: projectPath, restore: restore);
        try
        {
            var workspacePath = Path.GetFullPath(path: project.WorkspacePath);
            var manager = session?.GetManager(workspacePath: workspacePath) ?? CreateAnalyzerManager(workspacePath: workspacePath);
            var solutionProperties = CreateSolutionProperties(workspacePath: workspacePath);
            LoadProject(
                manager: manager,
                projectPath: projectPath,
                requestedTargetFramework: project.TargetFramework,
                isRootProject: true,
                state: state,
                solutionProperties: solutionProperties,
                cancellationToken: cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            state.Diagnostics.Add(
                item: new GenerationDiagnostic(
                    File: projectPath,
                    Line: null,
                    Column: null,
                    Severity: DiagnosticSeverity.Error,
                    Message: $"Buildalyzer failed to load project metadata: {exception.Message}",
                    Code: "TW0003"));
        }

        return state.ToResult();
    }

#pragma warning disable MA0051 // Method is too long
    private static void LoadProject(
        global::Buildalyzer.AnalyzerManager manager,
        string projectPath,
        string? requestedTargetFramework,
        bool isRootProject,
        LoadState state,
        IReadOnlyDictionary<string, string> solutionProperties,
        CancellationToken cancellationToken)
#pragma warning restore MA0051 // Method is too long
    {
        cancellationToken.ThrowIfCancellationRequested();
        projectPath = Path.GetFullPath(path: projectPath);
        if (!state.VisitedProjects.Add(item: projectPath))
        {
            return;
        }

        if (!File.Exists(path: projectPath))
        {
            state.Diagnostics.Add(
                item: new GenerationDiagnostic(
                    File: projectPath,
                    Line: null,
                    Column: null,
                    Severity: DiagnosticSeverity.Error,
                    Message: $"Project file does not exist: {projectPath}.",
                    Code: "TW0003"));
            return;
        }

        var analyzer = manager.GetProject(projectFilePath: projectPath);
        if (analyzer is null)
        {
            state.Diagnostics.Add(
                item: new GenerationDiagnostic(
                    File: projectPath,
                    Line: null,
                    Column: null,
                    Severity: DiagnosticSeverity.Error,
                    Message: $"Buildalyzer could not create a project analyzer for: {projectPath}.",
                    Code: "TW0003"));
            return;
        }

        ApplyGlobalProperties(analyzer: analyzer, properties: solutionProperties);

        var environmentOptions = CreateEnvironmentOptions(restore: state.Restore);
        var results = string.IsNullOrWhiteSpace(value: requestedTargetFramework)
            ? analyzer.Build(environmentOptions: environmentOptions)
            : analyzer.Build(targetFramework: requestedTargetFramework, environmentOptions: environmentOptions);
        var result = SelectResult(results: results, requestedTargetFramework: requestedTargetFramework);
        if (result is null)
        {
            state.Diagnostics.AddRange(
                collection: CreateBuildErrorDiagnostics(
                    results: results,
                    projectPath: projectPath,
                    fallbackMessage: $"Buildalyzer did not return metadata for project: {projectPath}."));
            return;
        }

        if (result.SourceFiles.Length == 0)
        {
            var capturedDiagnostics = GetCapturedBuildErrorDiagnostics(results: results, projectPath: projectPath);

            // Buildalyzer can report an overall "succeeded" result (for example when an unconditional
            // <Import> in an old-style, non-SDK project cannot be resolved) while still logging a real
            // MSBuild error and returning zero source files. Surface the captured error in that case
            // instead of silently treating the project as empty. See: https://github.com/AdaskoTheBeAsT/Typewriter/issues/69
            if (!result.Succeeded || capturedDiagnostics.Count > 0)
            {
                if (capturedDiagnostics.Count > 0)
                {
                    state.Diagnostics.AddRange(collection: capturedDiagnostics);
                }
                else
                {
                    state.Diagnostics.Add(
                        item: new GenerationDiagnostic(
                            File: projectPath,
                            Line: null,
                            Column: null,
                            Severity: DiagnosticSeverity.Error,
                            Message: $"Buildalyzer could not evaluate project: {projectPath}.",
                            Code: "TW0003"));
                }

                return;
            }
        }

        if (isRootProject)
        {
            state.ProjectDirectory = Path.GetDirectoryName(path: result.ProjectFilePath) ?? Environment.CurrentDirectory;
            state.TargetFramework = result.TargetFramework;
            state.NullableEnabled = IsEnabled(value: result.GetProperty(name: "Nullable"));
            state.ImplicitUsingsEnabled = IsEnabled(value: result.GetProperty(name: "ImplicitUsings"));
            state.GlobalUsings.UnionWith(other: GetImplicitUsings(enabled: state.ImplicitUsingsEnabled));
            state.PreprocessorSymbols.UnionWith(other: result.PreprocessorSymbols);
        }

        var currentProjectDirectory = Path.GetDirectoryName(path: result.ProjectFilePath) ?? Environment.CurrentDirectory;
        currentProjectDirectory = Path.GetFullPath(path: currentProjectDirectory);
        var projectReferences = result.ProjectReferences
            .Select(selector: Path.GetFullPath)
            .Where(predicate: File.Exists)
            .ToArray();
        var projectReferenceDirectories = projectReferences
            .Select(selector: Path.GetDirectoryName)
            .Where(predicate: directory => !string.IsNullOrWhiteSpace(value: directory))
            .Select(selector: directory => Path.GetFullPath(path: directory!))
            .Where(predicate: directory => !PathEquals(left: directory, right: currentProjectDirectory))
            .ToHashSet(comparer: PathComparer);

        state.SourceFiles.UnionWith(
            other: result.SourceFiles
                .Where(predicate: File.Exists)
                .Where(predicate: IsMetadataSourceFile)
                .Select(selector: Path.GetFullPath)
                .Where(predicate: path => !IsInAnyDirectory(path: path, directories: projectReferenceDirectories)));
        state.ReferencePaths.UnionWith(
            other: result.References
                .Where(predicate: File.Exists)
                .Select(selector: Path.GetFullPath));
        state.AnalyzerReferences.UnionWith(
            other: result.AnalyzerReferences
                .Select(selector: path => ResolveProjectRelativePath(projectPath: result.ProjectFilePath, path: path))
                .Where(predicate: File.Exists)
                .Select(selector: Path.GetFullPath));
        state.AdditionalFiles.UnionWith(
            other: result.AdditionalFiles
                .Select(selector: path => ResolveProjectRelativePath(projectPath: result.ProjectFilePath, path: path))
                .Where(predicate: File.Exists)
                .Select(selector: Path.GetFullPath));
        state.AnalyzerConfigFiles.UnionWith(
            other: (result as global::Buildalyzer.AnalyzerResult)?.CompilerCommand?.AnalyzerConfigPaths
                .Select(selector: path => path.ToString(format: null, formatProvider: System.Globalization.CultureInfo.InvariantCulture))
                .Select(selector: path => ResolveProjectRelativePath(projectPath: result.ProjectFilePath, path: path))
                .Where(predicate: File.Exists)
                .Select(selector: Path.GetFullPath)
                ?? []);

        foreach (var projectReference in projectReferences)
        {
            state.ProjectReferences.Add(item: projectReference);
        }
    }

    private static global::Buildalyzer.IAnalyzerResult? SelectResult(
        global::Buildalyzer.IAnalyzerResults results,
        string? requestedTargetFramework)
    {
        if (!string.IsNullOrWhiteSpace(value: requestedTargetFramework)
            && results.TryGetTargetFramework(targetFramework: requestedTargetFramework, result: out var requestedResult))
        {
            return requestedResult;
        }

        return results.Results.FirstOrDefault(predicate: result => result.Succeeded && result.SourceFiles.Length > 0)
            ?? results.Results.FirstOrDefault();
    }

    private static IReadOnlyList<GenerationDiagnostic> CreateBuildErrorDiagnostics(
        global::Buildalyzer.IAnalyzerResults results,
        string projectPath,
        string fallbackMessage)
    {
        var diagnostics = GetCapturedBuildErrorDiagnostics(results: results, projectPath: projectPath);
        if (diagnostics.Count > 0)
        {
            return diagnostics;
        }

        return
        [
            new GenerationDiagnostic(
                File: projectPath,
                Line: null,
                Column: null,
                Severity: DiagnosticSeverity.Error,
                Message: fallbackMessage,
                Code: "TW0003"),
        ];
    }

    private static IReadOnlyList<GenerationDiagnostic> GetCapturedBuildErrorDiagnostics(
        global::Buildalyzer.IAnalyzerResults results,
        string projectPath) =>
        results.BuildEventArguments
            .OfType<BuildErrorEventArgs>()
            .Select(selector: error => CreateBuildErrorDiagnostic(error: error, projectPath: projectPath))
            .DistinctBy(
                keySelector: diagnostic => new
                {
                    File = diagnostic.File ?? string.Empty,
                    diagnostic.Line,
                    diagnostic.Column,
                    diagnostic.Message,
                    Code = diagnostic.Code ?? string.Empty,
                })
            .ToArray();

    private static GenerationDiagnostic CreateBuildErrorDiagnostic(
        BuildErrorEventArgs error,
        string projectPath) =>
        new(
            File: ResolveBuildErrorFile(errorFile: error.File, projectPath: projectPath),
            Line: error.LineNumber > 0 ? error.LineNumber : null,
            Column: error.ColumnNumber > 0 ? error.ColumnNumber : null,
            Severity: DiagnosticSeverity.Error,
            Message: FormatBuildErrorMessage(error: error),
            Code: "TW0003");

    private static string FormatBuildErrorMessage(BuildErrorEventArgs error)
    {
        var message = string.IsNullOrWhiteSpace(value: error.Message)
            ? "MSBuild reported an error while evaluating project."
            : error.Message;
        if (string.IsNullOrWhiteSpace(value: error.Code)
            || message.Contains(value: error.Code, comparisonType: StringComparison.OrdinalIgnoreCase))
        {
            return message;
        }

        return error.Code + ": " + message;
    }

    private static string ResolveBuildErrorFile(
        string? errorFile,
        string projectPath)
    {
        if (string.IsNullOrWhiteSpace(value: errorFile))
        {
            return projectPath;
        }

        try
        {
            return Path.IsPathRooted(path: errorFile)
                ? Path.GetFullPath(path: errorFile)
                : Path.GetFullPath(
                    path: Path.Combine(
                        path1: Path.GetDirectoryName(path: projectPath) ?? Environment.CurrentDirectory,
                        path2: errorFile));
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
        {
            return errorFile;
        }
    }

    private static global::Buildalyzer.AnalyzerManager CreateAnalyzerManager(string workspacePath)
    {
        var solutionPath = ResolveSolutionPath(workspacePath: workspacePath);
        return solutionPath is not null
               && solutionPath.EndsWith(value: ".sln", comparisonType: StringComparison.OrdinalIgnoreCase)
                   ? new global::Buildalyzer.AnalyzerManager(solutionFilePath: solutionPath)
                   : new global::Buildalyzer.AnalyzerManager();
    }

    private static IReadOnlyDictionary<string, string> CreateSolutionProperties(string workspacePath)
    {
        var solutionPath = ResolveSolutionPath(workspacePath: workspacePath);
        if (solutionPath is null)
        {
            return new Dictionary<string, string>(comparer: StringComparer.OrdinalIgnoreCase);
        }

        var solutionDirectory = Path.GetDirectoryName(path: solutionPath) ?? Environment.CurrentDirectory;
        if (!solutionDirectory.EndsWith(value: Path.DirectorySeparatorChar))
        {
            solutionDirectory += Path.DirectorySeparatorChar;
        }

        return new Dictionary<string, string>(comparer: StringComparer.OrdinalIgnoreCase)
        {
            [key: "SolutionDir"] = solutionDirectory,
            [key: "SolutionPath"] = solutionPath,
            [key: "SolutionFileName"] = Path.GetFileName(path: solutionPath),
            [key: "SolutionName"] = Path.GetFileNameWithoutExtension(path: solutionPath),
            [key: "SolutionExt"] = Path.GetExtension(path: solutionPath),
        };
    }

    private static string? ResolveSolutionPath(string workspacePath)
    {
        var fullPath = Path.GetFullPath(path: workspacePath);
        if (IsSolutionFile(path: fullPath) && File.Exists(path: fullPath))
        {
            return fullPath;
        }

        if (!Directory.Exists(path: fullPath))
        {
            return null;
        }

        var solutionFiles = Directory.EnumerateFiles(path: fullPath, searchPattern: "*.sln", searchOption: SearchOption.TopDirectoryOnly)
            .Concat(second: Directory.EnumerateFiles(path: fullPath, searchPattern: "*.slnx", searchOption: SearchOption.TopDirectoryOnly))
            .Order(comparer: StringComparer.OrdinalIgnoreCase)
            .Take(count: 2)
            .ToArray();
        return solutionFiles.Length == 1
            ? solutionFiles[0]
            : null;
    }

    private static void ApplyGlobalProperties(
        global::Buildalyzer.IProjectAnalyzer analyzer,
        IReadOnlyDictionary<string, string> properties)
    {
        foreach (var property in properties)
        {
            analyzer.SetGlobalProperty(key: property.Key, value: property.Value);
        }
    }

    private static bool IsSolutionFile(string path) =>
        path.EndsWith(value: ".sln", comparisonType: StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(value: ".slnx", comparisonType: StringComparison.OrdinalIgnoreCase);

    private static global::Buildalyzer.Environment.EnvironmentOptions CreateEnvironmentOptions(bool restore)
    {
        var environmentOptions = new global::Buildalyzer.Environment.EnvironmentOptions
        {
            Restore = restore,
        };
        environmentOptions.Arguments.Add(item: "/nodeReuse:false");
        environmentOptions.GlobalProperties[key: CreateSatelliteAssembliesDependsOnPropertyName] = string.Empty;
        environmentOptions.GlobalProperties[key: PrepareForRunDependsOnPropertyName] = string.Empty;
        environmentOptions.GlobalProperties[key: "UseSharedCompilation"] = "false";
        environmentOptions.EnvironmentVariables[key: "MSBUILDDISABLENODEREUSE"] = "1";

        return environmentOptions;
    }

    private static ProjectLoadResult CreateErrorResult(
        string projectPath,
        string message) =>
        new(
            ProjectPath: projectPath,
            ProjectDirectory: Path.GetDirectoryName(path: projectPath) ?? Environment.CurrentDirectory,
            TargetFramework: null,
            NullableEnabled: false,
            ImplicitUsingsEnabled: false,
            SourceFiles: [],
            PreprocessorSymbols: [],
            GlobalUsings: [],
            ProjectReferences: [],
            ReferencePaths: [],
            AnalyzerReferences: [],
            AdditionalFiles: [],
            AnalyzerConfigFiles: [],
            Diagnostics:
            [
                new GenerationDiagnostic(
                    File: projectPath,
                    Line: null,
                    Column: null,
                    Severity: DiagnosticSeverity.Error,
                    Message: message,
                    Code: "TW0003"),
            ]);

    private static IEnumerable<string> GetImplicitUsings(bool enabled)
    {
        if (!enabled)
        {
            return [];
        }

#pragma warning disable CC0021 // Use nameof
        return
        [
            "System",
            "System.Collections.Generic",
            "System.IO",
            "System.Linq",
            "System.Net.Http",
            "System.Threading",
            "System.Threading.Tasks",
        ];
#pragma warning restore CC0021 // Use nameof
    }

    private static bool IsEnabled(string? value) =>
        value is not null
        && (value.Equals(value: "enable", comparisonType: StringComparison.OrdinalIgnoreCase)
            || value.Equals(value: "true", comparisonType: StringComparison.OrdinalIgnoreCase));

    private static string ResolveProjectRelativePath(
        string projectPath,
        string path)
    {
        if (Path.IsPathRooted(path: path))
        {
            return path;
        }

        var projectDirectory = Path.GetDirectoryName(path: projectPath) ?? Environment.CurrentDirectory;
        return Path.GetFullPath(path: Path.Combine(path1: projectDirectory, path2: path));
    }

    private static bool IsMetadataSourceFile(string path)
    {
        var fullPath = Path.GetFullPath(path: path);
        if (!fullPath.Contains(value: $"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", comparisonType: StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var fileName = Path.GetFileName(path: fullPath);
        return !fileName.EndsWith(value: ".AssemblyInfo.cs", comparisonType: StringComparison.OrdinalIgnoreCase)
            && !fileName.EndsWith(value: ".AssemblyAttributes.cs", comparisonType: StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSameOrChildPath(
        string path,
        string root)
    {
        var relativePath = Path.GetRelativePath(relativeTo: root, path: path);
        return string.Equals(a: relativePath, b: ".", comparisonType: StringComparison.Ordinal)
            || (!relativePath.StartsWith(value: "..", comparisonType: StringComparison.Ordinal)
                && !Path.IsPathRooted(path: relativePath));
    }

    private static bool PathEquals(
        string left,
        string right) =>
        string.Equals(
            a: Path.TrimEndingDirectorySeparator(path: Path.GetFullPath(path: left)),
            b: Path.TrimEndingDirectorySeparator(path: Path.GetFullPath(path: right)),
            comparisonType: StringComparison.OrdinalIgnoreCase);

    internal sealed class LoadSession : IProjectWorkspaceLoader
    {
        private static readonly int MaxConcurrentLoads = Math.Clamp(value: Environment.ProcessorCount, min: 1, max: 8);
        private static readonly SemaphoreSlim Concurrency = new(initialCount: MaxConcurrentLoads, maxCount: MaxConcurrentLoads);
        private static readonly SemaphoreSlim RestoreGate = new(initialCount: 1, maxCount: 1);
        private readonly Lock _sync = new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _restoreCovered = new(comparer: PathComparer);
        private readonly List<(string ProjectPath, string WorkspacePath)> _restorePending = [];
        private string? _workspacePath;
        private global::Buildalyzer.AnalyzerManager? _manager;

        public async Task<ProjectLoadResult> LoadAsync(ProjectContext project, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(argument: project);
            cancellationToken.ThrowIfCancellationRequested();
            var projectPath = Path.GetFullPath(path: project.ProjectPath);

            // Restore already covered the project references of every project loaded before.
            if (_restoreCovered.ContainsKey(key: projectPath))
            {
                return await LoadAsync(project: project, restore: false, cancellationToken: cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
            }

            var workspacePath = Path.GetFullPath(path: project.WorkspacePath);
            lock (_sync)
            {
                _restorePending.Add(item: (projectPath, workspacePath));
            }

            // Lets loads requested together register before the first of them restores.
            await Task.CompletedTask.ConfigureAwait(options: ConfigureAwaitOptions.ForceYielding);

            // Concurrent restores write the same obj files of shared project references.
            await RestoreGate.WaitAsync(cancellationToken: cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
            try
            {
                string[] pending;
                lock (_sync)
                {
                    _restorePending.RemoveAll(match: other => _restoreCovered.ContainsKey(key: other.ProjectPath));
                    pending = _restorePending
                        .Where(predicate: other => PathComparer.Equals(x: other.WorkspacePath, y: workspacePath))
                        .Select(selector: other => other.ProjectPath)
                        .ToArray();
                    _restorePending.RemoveAll(match: other => PathComparer.Equals(x: other.WorkspacePath, y: workspacePath));
                }

                // One restore for all waiting projects lets them load in parallel afterwards.
                if (pending.Length > 1 && await RestoreAsync(project: project, projectPaths: pending, cancellationToken: cancellationToken).ConfigureAwait(continueOnCapturedContext: false))
                {
                    foreach (var path in pending)
                    {
                        _restoreCovered.TryAdd(key: path, value: 0);
                    }
                }

                if (!_restoreCovered.ContainsKey(key: projectPath))
                {
                    return await LoadAsync(project: project, restore: true, cancellationToken: cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
                }
            }
            finally
            {
                RestoreGate.Release();
            }

            return await LoadAsync(project: project, restore: false, cancellationToken: cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
        }

        public global::Buildalyzer.AnalyzerManager GetManager(string workspacePath)
        {
            lock (_sync)
            {
                if (_manager is null || !PathComparer.Equals(x: _workspacePath, y: workspacePath))
                {
                    // Keep at most one workspace, and never reuse across metadata requests.
                    var manager = CreateAnalyzerManager(workspacePath: workspacePath);
                    _workspacePath = workspacePath;
                    _manager = manager;
                }

                return _manager;
            }
        }

        private static bool RequiresFrameworkMsBuild(global::Buildalyzer.Construction.IProjectFile projectFile) =>
            projectFile.RequiresNetFramework
            || (projectFile.TargetFrameworks.Length > 0 && projectFile.TargetFrameworks.All(predicate: IsNetFramework));

        private static bool IsNetFramework(string targetFramework) =>
            targetFramework.StartsWith(value: "net", comparisonType: StringComparison.OrdinalIgnoreCase)
            && targetFramework[3..].All(predicate: char.IsAsciiDigit);

        private Task<bool> RestoreAsync(ProjectContext project, IReadOnlyList<string> projectPaths, CancellationToken cancellationToken) =>
            Task.Factory.StartNew(
                function: () => RestoreProjects(project: project, projectPaths: projectPaths),
                cancellationToken: cancellationToken,
                creationOptions: TaskCreationOptions.LongRunning,
                scheduler: TaskScheduler.Default);

        private async Task<ProjectLoadResult> LoadAsync(ProjectContext project, bool restore, CancellationToken cancellationToken)
        {
            await Concurrency.WaitAsync(cancellationToken: cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
            try
            {
                var result = await Task.Factory.StartNew(
                    function: () => LoadCore(project: project, restore: restore, cancellationToken: cancellationToken, session: this),
                    cancellationToken: cancellationToken,
                    creationOptions: TaskCreationOptions.LongRunning,
                    scheduler: TaskScheduler.Default).ConfigureAwait(continueOnCapturedContext: false);
                if (!result.Diagnostics.Any(predicate: diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
                {
                    foreach (var reference in result.ProjectReferences)
                    {
                        _restoreCovered.TryAdd(key: Path.GetFullPath(path: reference), value: 0);
                    }
                }

                return result;
            }
            finally
            {
                Concurrency.Release();
            }
        }

        private bool RestoreProjects(ProjectContext project, IReadOnlyList<string> projectPaths)
        {
            try
            {
                var workspacePath = Path.GetFullPath(path: project.WorkspacePath);
                var manager = GetManager(workspacePath: workspacePath);

                // Restoring a .NET Framework project with the MSBuild of the .NET SDK loses its default runtime identifiers.
                var analyzer = projectPaths
                    .Select(selector: path => manager.GetProject(projectFilePath: path))
                    .MaxBy(keySelector: candidate => candidate is not null && RequiresFrameworkMsBuild(projectFile: candidate.ProjectFile));
                if (analyzer is null)
                {
                    return false;
                }

                ApplyGlobalProperties(analyzer: analyzer, properties: CreateSolutionProperties(workspacePath: workspacePath));
                var environmentOptions = CreateEnvironmentOptions(restore: false);
                environmentOptions.TargetsToBuild.Clear();
                environmentOptions.TargetsToBuild.Add(item: "Restore");

                // Buildalyzer escapes the semicolons of a global property, which would turn the list into one path.
                environmentOptions.EnvironmentVariables[key: "RestoreGraphProjectInput"] = string.Join(separator: ';', values: projectPaths);
                return analyzer.Build(environmentOptions: environmentOptions).OverallSuccess;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return false;
            }
        }
    }

    private sealed class LoadState
    {
        public LoadState(string projectPath, bool restore)
        {
            ProjectPath = projectPath;
            ProjectDirectory = Path.GetDirectoryName(path: projectPath) ?? Environment.CurrentDirectory;
            Restore = restore;
        }

        public string ProjectPath { get; }

        public bool Restore { get; }

        public string ProjectDirectory { get; set; }

        public string? TargetFramework { get; set; }

        public bool NullableEnabled { get; set; }

        public bool ImplicitUsingsEnabled { get; set; }

#pragma warning disable IDE0028
        public HashSet<string> VisitedProjects { get; } = new(comparer: PathComparer);

        public HashSet<string> SourceFiles { get; } = new(comparer: PathComparer);

        public HashSet<string> PreprocessorSymbols { get; } = new(comparer: StringComparer.Ordinal);

        public HashSet<string> GlobalUsings { get; } = new(comparer: StringComparer.Ordinal);

        public HashSet<string> ProjectReferences { get; } = new(comparer: PathComparer);

        public HashSet<string> ReferencePaths { get; } = new(comparer: PathComparer);

        public HashSet<string> AnalyzerReferences { get; } = new(comparer: PathComparer);

        public HashSet<string> AdditionalFiles { get; } = new(comparer: PathComparer);

        public HashSet<string> AnalyzerConfigFiles { get; } = new(comparer: PathComparer);
#pragma warning restore IDE0028

        public List<GenerationDiagnostic> Diagnostics { get; } = [];

        public ProjectLoadResult ToResult() =>
            new(
                ProjectPath: ProjectPath,
                ProjectDirectory: ProjectDirectory,
                TargetFramework: TargetFramework,
                NullableEnabled: NullableEnabled,
                ImplicitUsingsEnabled: ImplicitUsingsEnabled,
                SourceFiles: SourceFiles.Order(comparer: StringComparer.OrdinalIgnoreCase).ToArray(),
                PreprocessorSymbols: PreprocessorSymbols.Order(comparer: StringComparer.Ordinal).ToArray(),
                GlobalUsings: GlobalUsings.Order(comparer: StringComparer.Ordinal).ToArray(),
                ProjectReferences: ProjectReferences.Order(comparer: StringComparer.OrdinalIgnoreCase).ToArray(),
                ReferencePaths: ReferencePaths.Order(comparer: StringComparer.OrdinalIgnoreCase).ToArray(),
                AnalyzerReferences: AnalyzerReferences.Order(comparer: StringComparer.OrdinalIgnoreCase).ToArray(),
                AdditionalFiles: AdditionalFiles.Order(comparer: StringComparer.OrdinalIgnoreCase).ToArray(),
                AnalyzerConfigFiles: AnalyzerConfigFiles.Order(comparer: StringComparer.OrdinalIgnoreCase).ToArray(),
                Diagnostics: Diagnostics.ToArray());
    }
}
