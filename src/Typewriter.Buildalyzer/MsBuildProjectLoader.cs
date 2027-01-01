using Microsoft.Build.Framework;
using NuGet.Frameworks;
using Typewriter.Abstractions;

namespace Typewriter.Buildalyzer;

public sealed class MsBuildProjectLoader : IProjectWorkspaceLoader
{
    private const string BuildDependsOnPropertyName = "BuildDependsOn";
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

        return Task.FromResult(result: LoadCore(project: project, cancellationToken: cancellationToken));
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

        var state = new LoadState(projectPath: projectPath);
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

        var buildTargetFramework = ResolveBuildTargetFramework(
            projectFile: analyzer.ProjectFile,
            requestedTargetFramework: requestedTargetFramework);

        ApplyGlobalProperties(analyzer: analyzer, properties: solutionProperties);

        var isInnerBuild = !string.IsNullOrWhiteSpace(value: buildTargetFramework) || !analyzer.ProjectFile.IsMultiTargeted;
        var results = BuildProject(analyzer: analyzer, targetFramework: buildTargetFramework, isInnerBuild: isInnerBuild);

        // ProjectFile inspects raw XML without evaluating conditions or imports, so only MSBuild can tell whether the project is multi-targeted.
        if (isInnerBuild && string.IsNullOrWhiteSpace(value: buildTargetFramework) && IsMissingCompileTarget(results: results))
        {
            results = BuildProject(analyzer: analyzer, targetFramework: buildTargetFramework, isInnerBuild: false);
        }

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
            state.AssemblyName = result.GetProperty(name: "AssemblyName");
            state.NullableEnabled = IsEnabled(value: result.GetProperty(name: "Nullable"));
            state.ImplicitUsingsEnabled = IsEnabled(value: result.GetProperty(name: "ImplicitUsings"));
            state.GlobalUsings.UnionWith(other: GetImplicitUsings(enabled: state.ImplicitUsingsEnabled, result: result));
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

    private static string? ResolveBuildTargetFramework(
        global::Buildalyzer.Construction.IProjectFile projectFile,
        string? requestedTargetFramework)
    {
        if (string.IsNullOrWhiteSpace(value: requestedTargetFramework))
        {
            return null;
        }

        var declaredTargetFrameworks = projectFile.TargetFrameworks;
        if (declaredTargetFrameworks.Length == 0)
        {
            return null;
        }

        var exactMatch = declaredTargetFrameworks.FirstOrDefault(
            predicate: targetFramework => string.Equals(
                a: targetFramework,
                b: requestedTargetFramework,
                comparisonType: StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(value: exactMatch))
        {
            return exactMatch;
        }

        if (projectFile.IsMultiTargeted && AreConcreteTargetFrameworks(targetFrameworks: declaredTargetFrameworks))
        {
            return SelectNearestTargetFramework(
                requestedTargetFramework: requestedTargetFramework,
                candidateTargetFrameworks: declaredTargetFrameworks);
        }

        return null;
    }

    private static bool AreConcreteTargetFrameworks(IEnumerable<string> targetFrameworks) =>
        targetFrameworks.All(
            predicate: targetFramework =>
                !string.IsNullOrWhiteSpace(value: targetFramework)
                && !targetFramework.Contains(value: "$(", comparisonType: StringComparison.Ordinal)
                && !targetFramework.Contains(value: "@(", comparisonType: StringComparison.Ordinal)
                && !targetFramework.Contains(value: "%(", comparisonType: StringComparison.Ordinal));

    private static string? SelectNearestTargetFramework(
        string requestedTargetFramework,
        IEnumerable<string> candidateTargetFrameworks)
    {
        var requested = NuGetFramework.Parse(folderName: requestedTargetFramework);
        if (requested.IsUnsupported)
        {
            return null;
        }

        var parsedCandidates = new List<(string Raw, NuGetFramework Parsed)>();
        foreach (var candidate in candidateTargetFrameworks)
        {
            if (string.IsNullOrWhiteSpace(value: candidate))
            {
                continue;
            }

            var parsed = NuGetFramework.Parse(folderName: candidate);
            if (!parsed.IsUnsupported)
            {
                parsedCandidates.Add(item: (candidate, parsed));
            }
        }

        if (parsedCandidates.Count == 0)
        {
            return null;
        }

        var nearest = new FrameworkReducer().GetNearest(
            framework: requested,
            possibleFrameworks: parsedCandidates.Select(selector: candidate => candidate.Parsed));
        if (nearest is null)
        {
            return null;
        }

        return parsedCandidates
            .FirstOrDefault(predicate: candidate => candidate.Parsed.Equals(other: nearest))
            .Raw;
    }

    private static global::Buildalyzer.IAnalyzerResult? SelectResult(
        global::Buildalyzer.IAnalyzerResults results,
        string? requestedTargetFramework)
    {
        if (!string.IsNullOrWhiteSpace(value: requestedTargetFramework))
        {
            if (results.TryGetTargetFramework(targetFramework: requestedTargetFramework, result: out var requestedResult))
            {
                return requestedResult;
            }

            var candidateResults = results.Results
                .Where(predicate: result => !string.IsNullOrWhiteSpace(value: result.TargetFramework))
                .ToArray();
            var exactMatch = candidateResults.FirstOrDefault(
                predicate: result => string.Equals(
                    a: result.TargetFramework,
                    b: requestedTargetFramework,
                    comparisonType: StringComparison.OrdinalIgnoreCase));
            if (exactMatch is not null)
            {
                return exactMatch;
            }

            var succeededCandidates = candidateResults
                .Where(predicate: result => result.Succeeded && result.SourceFiles.Length > 0)
                .ToArray();
            var nearestPool = succeededCandidates.Length > 0 ? succeededCandidates : candidateResults;
            var nearestTargetFramework = SelectNearestTargetFramework(
                requestedTargetFramework: requestedTargetFramework,
                candidateTargetFrameworks: nearestPool.Select(selector: result => result.TargetFramework));
            if (!string.IsNullOrWhiteSpace(value: nearestTargetFramework))
            {
                var nearestResult = nearestPool.FirstOrDefault(
                    predicate: result => string.Equals(
                        a: result.TargetFramework,
                        b: nearestTargetFramework,
                        comparisonType: StringComparison.OrdinalIgnoreCase));
                if (nearestResult is not null)
                {
                    return nearestResult;
                }
            }
        }

        return results.Results.FirstOrDefault(predicate: result => result.Succeeded && result.SourceFiles.Length > 0)
            ?? results.Results.FirstOrDefault();
    }

    private static global::Buildalyzer.IAnalyzerResults BuildProject(
        global::Buildalyzer.IProjectAnalyzer analyzer,
        string? targetFramework,
        bool isInnerBuild)
    {
        var environmentOptions = CreateEnvironmentOptions(isInnerBuild: isInnerBuild);
        return string.IsNullOrWhiteSpace(value: targetFramework)
            ? analyzer.Build(environmentOptions: environmentOptions)
            : analyzer.Build(targetFramework: targetFramework, environmentOptions: environmentOptions);
    }

    private static bool IsMissingCompileTarget(global::Buildalyzer.IAnalyzerResults results) =>
        results.BuildEventArguments
            .OfType<BuildErrorEventArgs>()
            .Any(
                predicate: error =>
                    string.Equals(a: error.Code, b: "MSB4057", comparisonType: StringComparison.Ordinal)
                    && error.LineNumber == 0
                    && (error.Message?.Contains(value: "Compile", comparisonType: StringComparison.Ordinal) ?? false));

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

    private static global::Buildalyzer.Environment.EnvironmentOptions CreateEnvironmentOptions(bool isInnerBuild)
    {
        var environmentOptions = new global::Buildalyzer.Environment.EnvironmentOptions();
        environmentOptions.Arguments.Add(item: "/nodeReuse:false");
        environmentOptions.GlobalProperties[key: CreateSatelliteAssembliesDependsOnPropertyName] = string.Empty;
        environmentOptions.GlobalProperties[key: PrepareForRunDependsOnPropertyName] = string.Empty;
        environmentOptions.GlobalProperties[key: "UseSharedCompilation"] = "false";
        environmentOptions.EnvironmentVariables[key: "MSBUILDDISABLENODEREUSE"] = "1";

        // Clean and IncrementalClean delete build outputs; NonExistentFile still forces CoreCompile.
        environmentOptions.TargetsToBuild.Clear();
        if (isInnerBuild)
        {
            environmentOptions.TargetsToBuild.Add(item: "Compile");
        }
        else
        {
            // The outer build of a multi-targeted project has no Compile target.
            environmentOptions.TargetsToBuild.Add(item: "Build");
            environmentOptions.GlobalProperties[key: "InnerTargets"] = "Compile";

            // A conditional <TargetFrameworks> can evaluate to a single-targeted build where
            // Build ignores InnerTargets; reduce Build to Compile so IncrementalClean does not run.
            environmentOptions.GlobalProperties[key: BuildDependsOnPropertyName] = "Compile";
        }

        environmentOptions.GlobalProperties[key: "NonExistentFile"] = Path.Combine(path1: "__NonExistentSubDir__", path2: "__NonExistentFile__");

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

    private static string[] GetImplicitUsings(
        bool enabled,
        global::Buildalyzer.IAnalyzerResult result)
    {
        if (!enabled)
        {
            return [];
        }

        if (result.Items.TryGetValue(key: "Using", value: out var usingItems))
        {
            return usingItems
                .Where(predicate: item => !item.Metadata.TryGetValue(key: "Alias", value: out var alias) || string.IsNullOrWhiteSpace(value: alias))
                .Where(predicate: item => !item.Metadata.TryGetValue(key: "Static", value: out var isStatic) || !IsEnabled(value: isStatic))
                .Select(selector: item => item.ItemSpec)
                .ToArray();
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
        private readonly Lock _sync = new();
        private string? _workspacePath;
        private global::Buildalyzer.AnalyzerManager? _manager;

        public Task<ProjectLoadResult> LoadAsync(ProjectContext project, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(argument: project);
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Task.FromResult(result: LoadCore(project: project, cancellationToken: cancellationToken, session: this));
            }
        }

        public global::Buildalyzer.AnalyzerManager GetManager(string workspacePath)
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

    private sealed class LoadState
    {
        public LoadState(string projectPath)
        {
            ProjectPath = projectPath;
            ProjectDirectory = Path.GetDirectoryName(path: projectPath) ?? Environment.CurrentDirectory;
        }

        public string ProjectPath { get; }

        public string ProjectDirectory { get; set; }

        public string? TargetFramework { get; set; }

        public string? AssemblyName { get; set; }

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
                Diagnostics: Diagnostics.ToArray())
            {
                AssemblyName = AssemblyName,
            };
    }
}
