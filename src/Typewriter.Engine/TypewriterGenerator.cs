using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Typewriter.Abstractions;

namespace Typewriter.Engine;

public sealed class TypewriterGenerator : ITypewriterGenerator
{
    private const char IncludedProjectCacheKeySeparator = '\0';
    private const int MaxTemplateDocumentCacheEntries = 256;
    private static readonly ConcurrentDictionary<TemplateDocumentCacheKey, TemplateDocumentCacheEntry> TemplateDocumentCache = new();
    private static readonly ConcurrentQueue<TemplateDocumentCacheKey> TemplateDocumentCacheOrder = new();
    private readonly IGeneratedFileWriter _fileWriter;
    private readonly IProjectMetadataProvider _metadataProvider;
    private readonly GeneratedFilePlanner _planner;
    private readonly ITemplateDiscovery _templateDiscovery;
    private readonly TemplateRenderer _templateRenderer;

    public TypewriterGenerator(
        ITemplateDiscovery templateDiscovery,
        IProjectMetadataProvider metadataProvider,
        IGeneratedFileWriter fileWriter)
        : this(
            templateDiscovery: templateDiscovery,
            metadataProvider: metadataProvider,
            fileWriter: fileWriter,
            templateRenderer: new TemplateRenderer(typeMapper: new TypeScriptTypeMapper()),
            planner: new GeneratedFilePlanner())
    {
    }

    public TypewriterGenerator(
        ITemplateDiscovery templateDiscovery,
        IProjectMetadataProvider metadataProvider,
        IGeneratedFileWriter fileWriter,
        TemplateRenderer templateRenderer,
        GeneratedFilePlanner planner)
    {
        _templateDiscovery = templateDiscovery;
        _metadataProvider = metadataProvider;
        _fileWriter = fileWriter;
        _templateRenderer = templateRenderer;
        _planner = planner;
    }

    public async Task<GenerationResult> GenerateAsync(
        GenerationRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(argument: request);

        var stopwatch = Stopwatch.StartNew();
        var performanceTrace = GenerationPerformanceTrace.Create();
        var diagnostics = new List<GenerationDiagnostic>();
        var generatedFiles = new List<GeneratedFile>();
        var plannedOutputPaths = new Dictionary<string, string>(comparer: StringComparer.OrdinalIgnoreCase);

        var resolutionStopwatch = Stopwatch.StartNew();
        var workspace = new WorkspaceContext(RootPath: WorkspaceProjectResolver.ResolveWorkspacePath(request: request));
        var projectPaths = WorkspaceProjectResolver.ResolveProjectPaths(
            request: request,
            workspacePath: workspace.RootPath,
            diagnostics: diagnostics,
            checkForTemplates: _templateDiscovery is FileSystemTemplateDiscovery);
        performanceTrace.Add(stage: "Workspace/project resolution", elapsed: resolutionStopwatch.Elapsed);
        if (projectPaths.Count == 0)
        {
            return CreateResult(stopwatch: stopwatch, generatedFiles: generatedFiles, diagnostics: diagnostics, request: request, performanceTrace: performanceTrace);
        }

        var defaultsStopwatch = Stopwatch.StartNew();
        var renderDefaults = TemplateRenderDefaults.FromConfiguration(
            configuration: request.Configuration,
            solutionFullName: ResolveSolutionFullName(workspaceRootPath: workspace.RootPath));
        performanceTrace.Add(stage: "Render default resolution", elapsed: defaultsStopwatch.Elapsed);
        var incrementalChangedSourcePaths = ResolveIncrementalChangedSourcePaths(request: request);
        using var ownership = await OpenOwnershipAsync(
            request: request,
            workspace: workspace,
            projectPaths: projectPaths,
            cancellationToken: cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
        foreach (var projectPath in projectPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await GenerateProjectAsync(
                request: request,
                workspace: workspace,
                templateWorkspace: CreateProjectWorkspace(request: request, workspace: workspace, projectPath: projectPath, projectCount: projectPaths.Count),
                projectPath: projectPath,
                renderDefaults: renderDefaults,
                incrementalChangedSourcePaths: incrementalChangedSourcePaths,
                diagnostics: diagnostics,
                generatedFiles: generatedFiles,
                plannedOutputPaths: plannedOutputPaths,
                ownership: ownership,
                performanceTrace: performanceTrace,
                cancellationToken: cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
        }

        var deletedFiles = await ReconcileOwnershipAsync(
            ownership: ownership,
            request: request,
            isFullRun: incrementalChangedSourcePaths is null,
            diagnostics: diagnostics,
            cancellationToken: cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
        return CreateResult(stopwatch: stopwatch, generatedFiles: generatedFiles, diagnostics: diagnostics, request: request, performanceTrace: performanceTrace)
            with { DeletedFiles = deletedFiles };
    }

    private static Task<IReadOnlyList<string>> ReconcileOwnershipAsync(
        GeneratedOutputOwnership? ownership,
        GenerationRequest request,
        bool isFullRun,
        IReadOnlyList<GenerationDiagnostic> diagnostics,
        CancellationToken cancellationToken) =>
        ownership?.ReconcileAsync(
            canPrune: request.Configuration.Output.CleanStaleFiles
                && isFullRun
                && IsSuccessful(diagnostics: diagnostics, request: request)
                && !diagnostics.Any(predicate: diagnostic => string.Equals(a: diagnostic.Code, b: DiagnosticCodes.IncludedProjectNotFound, comparisonType: StringComparison.Ordinal)),
            cancellationToken: cancellationToken)
        ?? Task.FromResult<IReadOnlyList<string>>(result: []);

    private static void ReportDuplicateOutputPath(
        TemplateDocument template,
        GeneratedFile plannedFile,
        ICollection<GenerationDiagnostic> diagnostics,
        IDictionary<string, string> plannedOutputPaths)
    {
        var normalizedPath = Path.GetFullPath(path: plannedFile.Path);
        if (!plannedOutputPaths.TryGetValue(key: normalizedPath, value: out var firstTemplatePath))
        {
            plannedOutputPaths[key: normalizedPath] = template.Path;
            return;
        }

        var message = string.Equals(a: firstTemplatePath, b: template.Path, comparisonType: StringComparison.OrdinalIgnoreCase)
            ? $"Template '{template.Path}' generates the output file '{normalizedPath}' more than once. The last render wins."
            : $"Output file '{normalizedPath}' is generated by more than one template: '{firstTemplatePath}' and '{template.Path}'. The last render wins.";
        diagnostics.Add(
            item: new GenerationDiagnostic(
                File: template.Path,
                Line: null,
                Column: null,
                Severity: DiagnosticSeverity.Warning,
                Message: message,
                Code: DiagnosticCodes.DuplicateGeneratedOutput));
    }

    private static void ReportUnresolvedIncludedProjects(
        TemplateDocument template,
        IEnumerable<string> unresolvedNames,
        ICollection<GenerationDiagnostic> diagnostics)
    {
        foreach (var unresolvedName in unresolvedNames.Distinct(comparer: StringComparer.OrdinalIgnoreCase))
        {
            diagnostics.Add(
                item: new GenerationDiagnostic(
                    File: template.Path,
                    Line: null,
                    Column: null,
                    Severity: DiagnosticSeverity.Warning,
                    Message: $"Project '{unresolvedName}' passed to Settings.IncludeProject was not found in the workspace.",
                    Code: DiagnosticCodes.IncludedProjectNotFound));
        }
    }

    private static bool ShouldRenderPerSourceFile(
        TemplateDocument template,
        ProjectMetadata project,
        TemplateRenderInspection? inspection = null)
    {
        return template.OutputPath is null
            && inspection?.IsSingleFileMode != true
            && project.SourceFiles.Any(predicate: sourceFile => sourceFile.Types.Count > 0 || sourceFile.Delegates.Count > 0);
    }

    /// <summary>
    /// Resolves the changed source-file paths usable for incremental per-source-file
    /// rendering. Returns <c>null</c> when a full generation is required: unknown
    /// provenance, incremental generation disabled, validation mode, deleted or renamed
    /// inputs, or any changed input that is not a C# source file (templates, project
    /// files, configuration, and other shape inputs always trigger a full generation).
    /// </summary>
    /// <param name="request">The generation request.</param>
    /// <returns>The full paths of the changed source files, or <c>null</c>.</returns>
    private static IReadOnlyCollection<string>? ResolveIncrementalChangedSourcePaths(GenerationRequest request)
    {
        if (request.ChangedInputs is null
            || request.ChangedInputs.Count == 0
            || request.Mode != GenerationMode.Generate
            || !request.Configuration.Generation.IsIncrementalEnabled)
        {
            return null;
        }

        var changedSourcePaths = new HashSet<string>(comparer: StringComparer.OrdinalIgnoreCase);
        foreach (var changedInput in request.ChangedInputs)
        {
            if (changedInput.Kind is ChangedInputKind.Deleted or ChangedInputKind.Renamed
                || !Path.GetExtension(path: changedInput.FullPath).Equals(value: ".cs", comparisonType: StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            try
            {
                _ = changedSourcePaths.Add(item: Path.GetFullPath(path: changedInput.FullPath));
            }
            catch (ArgumentException)
            {
                return null;
            }
            catch (NotSupportedException)
            {
                return null;
            }
            catch (PathTooLongException)
            {
                return null;
            }
        }

        return changedSourcePaths;
    }

    private static IReadOnlyList<SourceFileRenderContext> FilterSourceFileRenderContexts(
        IReadOnlyList<SourceFileRenderContext> renderContexts,
        ProjectMetadataIndex metadataIndex,
        IReadOnlyCollection<string>? incrementalChangedSourcePaths)
    {
        if (incrementalChangedSourcePaths is null || renderContexts.Count == 0)
        {
            return renderContexts;
        }

        var affectedSourceFiles = metadataIndex.GetAffectedSourceFiles(changedSourcePaths: incrementalChangedSourcePaths);
        if (affectedSourceFiles.Count == 0)
        {
            return [];
        }

        var affectedSourceFileSet = new HashSet<string>(collection: affectedSourceFiles, comparer: StringComparer.OrdinalIgnoreCase);
        return renderContexts
            .Where(predicate: renderContext => affectedSourceFileSet.Contains(item: renderContext.SourceFile.Path))
            .ToArray();
    }

    private static bool RequiresSingleFileModeInspection(TemplateDocument template) =>
        template.OutputPath is null
        && template.CodeBlocks.Any(predicate: block => block.Content.Contains(value: "SingleFileMode", comparisonType: StringComparison.Ordinal));

    private static bool RequiresIncludedProjectsInspection(TemplateDocument template) =>
        template.CodeBlocks.Any(predicate: block => block.Content.Contains(value: "IncludeProject", comparisonType: StringComparison.Ordinal));

    private static bool RequiresCurrentProjectExclusionInspection(TemplateDocument template) =>
        template.CodeBlocks.Any(predicate: block => block.Content.Contains(value: "ExcludeCurrentProject", comparisonType: StringComparison.Ordinal));

    private static bool TryInspectTemplate(
        TemplateDocument template,
        ProjectMetadata project,
        ProjectMetadataIndex? projectIndex,
        TemplateRenderDefaults renderDefaults,
        CompiledTemplateFactory? compiledTemplateFactory,
        ICollection<GenerationDiagnostic> diagnostics,
        out TemplateRenderInspection? inspection)
    {
        var inspectionDiagnostics = new List<GenerationDiagnostic>();
        inspection = TemplateRenderer.InspectTemplate(
            template: template,
            metadata: project,
            diagnostics: inspectionDiagnostics,
            defaults: renderDefaults,
            compiledTemplateFactory: compiledTemplateFactory,
            metadataIndex: projectIndex);
        if (!inspectionDiagnostics.Any(predicate: diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
        {
            return true;
        }

        foreach (var inspectionDiagnostic in inspectionDiagnostics)
        {
            diagnostics.Add(item: inspectionDiagnostic);
        }

        return false;
    }

    private static TemplateRenderResult ApplyLegacySourceOutputPath(
        SourceFileMetadata sourceFile,
        TemplateRenderResult renderResult,
        FileNameConvention fileNameConvention)
    {
        if (!string.IsNullOrWhiteSpace(value: renderResult.OutputPath))
        {
            return renderResult;
        }

        var outputFileName = FileNameConventionFormatter.Format(
            value: Path.GetFileNameWithoutExtension(path: sourceFile.Path),
            convention: fileNameConvention)
            + NormalizeOutputExtension(outputExtension: renderResult.OutputExtension);
        var outputPath = string.IsNullOrWhiteSpace(value: renderResult.OutputDirectory)
            ? outputFileName
            : Path.Combine(path1: renderResult.OutputDirectory, path2: outputFileName);

        return renderResult with { OutputPath = outputPath };
    }

    private static string NormalizeOutputExtension(string? outputExtension)
    {
        if (string.IsNullOrWhiteSpace(value: outputExtension))
        {
            return ".ts";
        }

        return outputExtension.StartsWith(value: '.')
            ? outputExtension
            : "." + outputExtension;
    }

    private static ProjectMetadata CreateSourceFileProject(
        ProjectMetadata project,
        SourceFileMetadata sourceFile)
    {
        return new ProjectMetadata(
            ProjectPath: project.ProjectPath,
            SourceFiles: [sourceFile],
            Types: sourceFile.Types,
            Diagnostics: [])
        {
            Delegates = sourceFile.Delegates,
        };
    }

    private static IReadOnlyList<SourceFileRenderContext> CreateSourceFileRenderContexts(
        ProjectMetadata project,
        ProjectMetadataIndex metadataIndex)
    {
        var contexts = new List<SourceFileRenderContext>();
        foreach (var sourceFile in project.SourceFiles.Where(predicate: sourceFile => sourceFile.Types.Count > 0 || sourceFile.Delegates.Count > 0))
        {
            var sourceProject = CreateSourceFileProject(project: project, sourceFile: sourceFile);
            contexts.Add(
                item: new SourceFileRenderContext(
                    SourceFile: sourceFile,
                    Project: sourceProject,
                    MetadataIndex: metadataIndex));
        }

        return contexts;
    }

    private static TemplateDocument ParseTemplate(
        TemplateFile templateFile,
        ICollection<GenerationDiagnostic> diagnostics)
    {
        if (!TryCreateTemplateDocumentCacheKey(templateFile: templateFile, cacheKey: out var cacheKey))
        {
            return TemplateDocument.Parse(template: templateFile, diagnostics: diagnostics);
        }

        if (!TemplateDocumentCache.TryGetValue(key: cacheKey, value: out var entry)
            || !entry.SourceContent.Equals(value: templateFile.Content, comparisonType: StringComparison.Ordinal))
        {
            var parseDiagnostics = new List<GenerationDiagnostic>();
            entry = new TemplateDocumentCacheEntry(
                Document: TemplateDocument.Parse(template: templateFile, diagnostics: parseDiagnostics),
                Diagnostics: parseDiagnostics.ToArray(),
                SourceContent: templateFile.Content);
            if (TemplateDocumentCache.TryAdd(key: cacheKey, value: entry))
            {
                TemplateDocumentCacheOrder.Enqueue(item: cacheKey);
                TrimTemplateDocumentCache();
            }
            else
            {
                TemplateDocumentCache[key: cacheKey] = entry;
            }
        }

        foreach (var diagnostic in entry.Diagnostics)
        {
            diagnostics.Add(item: diagnostic);
        }

        return entry.Document;
    }

    private static void TrimTemplateDocumentCache()
    {
        while (TemplateDocumentCache.Count > MaxTemplateDocumentCacheEntries)
        {
            if (!TemplateDocumentCacheOrder.TryDequeue(result: out var cacheKey))
            {
                return;
            }

            _ = TemplateDocumentCache.TryRemove(key: cacheKey, value: out _);
        }
    }

    private static bool TryCreateTemplateDocumentCacheKey(
        TemplateFile templateFile,
        out TemplateDocumentCacheKey cacheKey)
    {
        try
        {
            var fullPath = Path.GetFullPath(path: templateFile.Path);
            if (!File.Exists(path: fullPath))
            {
                cacheKey = default!;
                return false;
            }

#pragma warning disable SCS0018
            var file = new FileInfo(fileName: fullPath);
#pragma warning restore SCS0018
            cacheKey = new TemplateDocumentCacheKey(
                Path: fullPath,
                Length: file.Length,
                LastWriteTicks: file.LastWriteTimeUtc.Ticks);
            return true;
        }
        catch (ArgumentException ex)
        {
            _ = ex;
        }
        catch (IOException ex)
        {
            _ = ex;
        }
        catch (NotSupportedException ex)
        {
            _ = ex;
        }
        catch (UnauthorizedAccessException ex)
        {
            _ = ex;
        }

        cacheKey = default!;
        return false;
    }

    private static string? ResolveSolutionFullName(string workspaceRootPath)
    {
        var fullPath = Path.GetFullPath(path: workspaceRootPath);
        var isSolutionFile = fullPath.EndsWith(value: ".sln", comparisonType: StringComparison.OrdinalIgnoreCase)
            || fullPath.EndsWith(value: ".slnx", comparisonType: StringComparison.OrdinalIgnoreCase);
        return isSolutionFile && File.Exists(path: fullPath)
            ? fullPath
            : null;
    }

    private static WorkspaceContext CreateProjectWorkspace(
        GenerationRequest request,
        WorkspaceContext workspace,
        string projectPath,
        int projectCount)
    {
        if (!string.IsNullOrWhiteSpace(value: request.TemplateSearchPath))
        {
            var workspaceBasePath = File.Exists(path: workspace.RootPath)
                ? Path.GetDirectoryName(path: workspace.RootPath) ?? Environment.CurrentDirectory
                : workspace.RootPath;
            var templateSearchPath = Path.IsPathRooted(path: request.TemplateSearchPath)
                ? request.TemplateSearchPath
                : Path.Combine(path1: workspaceBasePath, path2: request.TemplateSearchPath);
            return new WorkspaceContext(RootPath: Path.GetFullPath(path: templateSearchPath));
        }

        if (projectCount <= 1 || !string.IsNullOrWhiteSpace(value: request.TemplatePath))
        {
            return workspace;
        }

        return new WorkspaceContext(
            RootPath: Path.GetDirectoryName(path: Path.GetFullPath(path: projectPath))
                      ?? workspace.RootPath);
    }

    private static GenerationResult CreateResult(
        Stopwatch stopwatch,
        IReadOnlyList<GeneratedFile> generatedFiles,
        ICollection<GenerationDiagnostic> diagnostics,
        GenerationRequest request,
        GenerationPerformanceTrace performanceTrace)
    {
        stopwatch.Stop();
        performanceTrace.Add(stage: "Total generation", elapsed: stopwatch.Elapsed);
        performanceTrace.AddDiagnostics(diagnostics: diagnostics, file: request.WorkspacePath ?? request.ProjectPath ?? request.TemplatePath ?? Environment.CurrentDirectory);
        return new GenerationResult(
            Success: IsSuccessful(diagnostics: diagnostics, request: request),
            GeneratedFiles: generatedFiles,
            Diagnostics: diagnostics.ToArray(),
            Duration: stopwatch.Elapsed);
    }

    private static bool IsSuccessful(
        IEnumerable<GenerationDiagnostic> diagnostics,
        GenerationRequest request) =>
        !diagnostics.Any(predicate: diagnostic => diagnostic.Severity == DiagnosticSeverity.Error
            || (request.Configuration.Diagnostics.FailOnWarning && diagnostic.Severity == DiagnosticSeverity.Warning));

    private static CompiledTemplateFactory? CreateCompiledTemplateFactory(
        TemplateDocument template,
        ICollection<GenerationDiagnostic> diagnostics) =>
        !template.HasCompiledCode
            ? null
            : TemplateRuntimeCompiler.CompileFactory(template: template, diagnostics: diagnostics);

    private Task<GeneratedOutputOwnership?> OpenOwnershipAsync(
        GenerationRequest request,
        WorkspaceContext workspace,
        IReadOnlyList<string> projectPaths,
        CancellationToken cancellationToken)
    {
        return _fileWriter is not FileSystemGeneratedFileWriter || request.Mode != GenerationMode.Generate || request.Configuration.Output.DryRun
            ? Task.FromResult<GeneratedOutputOwnership?>(result: null)
            : GeneratedOutputOwnership.OpenAsync(
                workspacePath: workspace.RootPath,
                projectPaths: projectPaths,
                request: request,
                cancellationToken: cancellationToken);
    }

#pragma warning disable MA0051,S107,S3776
    private async Task GenerateProjectAsync(
        GenerationRequest request,
        WorkspaceContext workspace,
        WorkspaceContext templateWorkspace,
        string projectPath,
        TemplateRenderDefaults renderDefaults,
        IReadOnlyCollection<string>? incrementalChangedSourcePaths,
        ICollection<GenerationDiagnostic> diagnostics,
        ICollection<GeneratedFile> generatedFiles,
        IDictionary<string, string> plannedOutputPaths,
        GeneratedOutputOwnership? ownership,
        GenerationPerformanceTrace performanceTrace,
        CancellationToken cancellationToken)
#pragma warning restore MA0051,S107,S3776
    {
        var templateDiscoveryStopwatch = Stopwatch.StartNew();
        var templates = await _templateDiscovery.FindTemplatesAsync(
            workspace: templateWorkspace,
            request: request,
            cancellationToken: cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
        performanceTrace.Add(stage: $"Template discovery ({Path.GetFileName(path: projectPath)})", elapsed: templateDiscoveryStopwatch.Elapsed);

        if (templates.Count == 0)
        {
            return;
        }

        TemplateProjectContext? currentProject = null;
        ProjectMetadata? emptyProject = null;
        var includedProjectCache = new Dictionary<string, TemplateProjectContext>(comparer: StringComparer.OrdinalIgnoreCase);
        var excludedProjectCache = new Dictionary<string, TemplateProjectContext>(comparer: StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<SourceFileRenderContext>? sourceFileRenderContexts = null;
        foreach (var templateFile in templates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var templateStatistics = performanceTrace.CreateTemplateStatistics(templatePath: templateFile.Path);
            var templateDiagnostics = new List<GenerationDiagnostic>();
            var templateParseStopwatch = Stopwatch.StartNew();
            var template = ParseTemplate(templateFile: templateFile, diagnostics: templateDiagnostics);
#pragma warning disable CA2000
            var compiledTemplateFactory = CreateCompiledTemplateFactory(template: template, diagnostics: templateDiagnostics);
#pragma warning restore CA2000
            performanceTrace.Add(stage: $"Template parse/compile ({Path.GetFileName(path: templateFile.Path)})", elapsed: templateParseStopwatch.Elapsed);
            try
            {
                if (templateDiagnostics.Any(predicate: diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
                {
                    foreach (var templateDiagnostic in templateDiagnostics)
                    {
                        diagnostics.Add(item: templateDiagnostic);
                    }

                    continue;
                }

                TemplateRenderInspection? renderInspection = null;
                if (RequiresCurrentProjectExclusionInspection(template: template))
                {
                    emptyProject ??= new ProjectMetadata(ProjectPath: projectPath, SourceFiles: [], Types: [], Diagnostics: []);
                    if (!TryInspectTemplate(
                            template: template,
                            project: emptyProject,
                            projectIndex: null,
                            renderDefaults: renderDefaults,
                            compiledTemplateFactory: compiledTemplateFactory,
                            diagnostics: diagnostics,
                            inspection: out renderInspection))
                    {
                        continue;
                    }
                }

                TemplateProjectContext templateProjectContext;
                if (renderInspection is { IsCurrentProjectExcluded: true, IncludedProjects.Count: > 0 })
                {
                    templateProjectContext = await ResolveIncludedProjectsAsync(
                        request: request,
                        workspace: workspace,
                        template: template,
                        project: emptyProject!,
                        projectIndex: ProjectMetadataIndex.Create(metadata: emptyProject!),
                        includedProjectNames: renderInspection.IncludedProjects,
                        includedProjectCache: excludedProjectCache,
                        diagnostics: diagnostics,
                        performanceTrace: performanceTrace,
                        cancellationToken: cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
                }
                else
                {
                    if (currentProject is null)
                    {
                        var metadataStopwatch = Stopwatch.StartNew();
                        var project = await _metadataProvider.GetMetadataAsync(
                            project: new ProjectContext(
                                ProjectPath: projectPath,
                                WorkspacePath: workspace.RootPath,
                                TargetFramework: request.Configuration.DefaultTargetFramework,
                                RunFullDiagnostics: request.Mode == GenerationMode.Validate)
                            {
                                PerformanceSink = performanceTrace.MetadataSink,
                            },
                            cancellationToken: cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
                        performanceTrace.Add(stage: $"Metadata load ({Path.GetFileName(path: projectPath)})", elapsed: metadataStopwatch.Elapsed);
                        foreach (var diagnostic in project.Diagnostics)
                        {
                            diagnostics.Add(item: diagnostic);
                        }

                        if (project.Diagnostics.Any(predicate: diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
                        {
                            return;
                        }

                        currentProject = new TemplateProjectContext(Metadata: project, Index: ProjectMetadataIndex.Create(metadata: project));
                    }

                    if (renderInspection is null
                        && (RequiresSingleFileModeInspection(template: template) || RequiresIncludedProjectsInspection(template: template))
                        && !TryInspectTemplate(
                            template: template,
                            project: currentProject.Metadata,
                            projectIndex: currentProject.Index,
                            renderDefaults: renderDefaults,
                            compiledTemplateFactory: compiledTemplateFactory,
                            diagnostics: diagnostics,
                            inspection: out renderInspection))
                    {
                        continue;
                    }

                    templateProjectContext = currentProject;
                    if (renderInspection is not null && renderInspection.IncludedProjects.Count > 0)
                    {
                        templateProjectContext = await ResolveIncludedProjectsAsync(
                            request: request,
                            workspace: workspace,
                            template: template,
                            project: currentProject.Metadata,
                            projectIndex: currentProject.Index,
                            includedProjectNames: renderInspection.IncludedProjects,
                            includedProjectCache: includedProjectCache,
                            diagnostics: diagnostics,
                            performanceTrace: performanceTrace,
                            cancellationToken: cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
                    }
                }

                var templateProject = templateProjectContext.Metadata;
                var templateIndex = templateProjectContext.Index;
                if (ShouldRenderPerSourceFile(template: template, project: templateProject, inspection: renderInspection))
                {
                    foreach (var templateDiagnostic in templateDiagnostics)
                    {
                        diagnostics.Add(item: templateDiagnostic);
                    }

                    IReadOnlyList<SourceFileRenderContext> renderContexts;
                    if (ReferenceEquals(objA: templateProjectContext, objB: currentProject))
                    {
                        sourceFileRenderContexts ??= CreateSourceFileRenderContexts(project: templateProject, metadataIndex: templateIndex);
                        renderContexts = sourceFileRenderContexts;
                    }
                    else
                    {
                        renderContexts = CreateSourceFileRenderContexts(project: templateProject, metadataIndex: templateIndex);
                    }

                    renderContexts = FilterSourceFileRenderContexts(
                        renderContexts: renderContexts,
                        metadataIndex: templateIndex,
                        incrementalChangedSourcePaths: incrementalChangedSourcePaths);
                    foreach (var sourceContext in renderContexts)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var sourceDiagnostics = new List<GenerationDiagnostic>();
                        var sourceRenderStarted = performanceTrace.Start();
                        var sourceRenderResult = _templateRenderer.RenderTemplate(
                            template: template,
                            metadata: sourceContext.Project,
                            diagnostics: sourceDiagnostics,
                            defaults: renderDefaults,
                            compiledTemplateFactory: compiledTemplateFactory,
                            metadataIndex: sourceContext.MetadataIndex);
                        templateStatistics?.RecordRender(sourcePath: sourceContext.SourceFile.Path, started: sourceRenderStarted);
                        foreach (var sourceDiagnostic in sourceDiagnostics)
                        {
                            diagnostics.Add(item: sourceDiagnostic);
                        }

                        if (sourceDiagnostics.Any(predicate: diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
                        {
                            continue;
                        }

                        if (sourceRenderResult.RootItemCount == 0)
                        {
                            if (ownership is not null
                                && incrementalChangedSourcePaths is null
                                && request.Configuration.Output.CleanStaleFiles
                                && !sourceRenderResult.UsesOutputFilenameFactory)
                            {
                                var legacyOutput = ApplyLegacySourceOutputPath(
                                    sourceFile: sourceContext.SourceFile,
                                    renderResult: sourceRenderResult,
                                    fileNameConvention: request.Configuration.Output.FileNameConvention);
                                ownership.ConsiderLegacyPath(
                                    path: GeneratedFilePlanner.ResolveOutputPath(
                                        template: template,
                                        configuredOutputPath: legacyOutput.OutputPath,
                                        fileNameConvention: request.Configuration.Output.FileNameConvention),
                                    templatePath: template.Path);
                            }

                            continue;
                        }

                        sourceRenderResult = ApplyLegacySourceOutputPath(
                            sourceFile: sourceContext.SourceFile,
                            renderResult: sourceRenderResult,
                            fileNameConvention: request.Configuration.Output.FileNameConvention);
                        await PlanAndWriteAsync(
                            request: request,
                            templateWorkspace: templateWorkspace,
                            template: template,
                            renderResult: sourceRenderResult,
                            diagnostics: diagnostics,
                            generatedFiles: generatedFiles,
                            plannedOutputPaths: plannedOutputPaths,
                            ownership: ownership,
                            perSourceFile: true,
                            statistics: templateStatistics,
                            cancellationToken: cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
                    }

                    continue;
                }

                var renderStarted = performanceTrace.Start();
                var renderResult = _templateRenderer.RenderTemplate(
                    template: template,
                    metadata: templateProject,
                    diagnostics: templateDiagnostics,
                    defaults: renderDefaults,
                    compiledTemplateFactory: compiledTemplateFactory,
                    metadataIndex: templateIndex);
                templateStatistics?.RecordRender(sourcePath: template.Path, started: renderStarted);
                performanceTrace.AddElapsed(stage: $"Render template ({Path.GetFileName(path: template.Path)})", started: renderStarted);
                foreach (var templateDiagnostic in templateDiagnostics)
                {
                    diagnostics.Add(item: templateDiagnostic);
                }

                await PlanAndWriteAsync(
                    request: request,
                    templateWorkspace: templateWorkspace,
                    template: template,
                    renderResult: renderResult,
                    diagnostics: diagnostics,
                    generatedFiles: generatedFiles,
                    plannedOutputPaths: plannedOutputPaths,
                    ownership: ownership,
                    perSourceFile: false,
                    statistics: templateStatistics,
                    cancellationToken: cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
            }
            finally
            {
                compiledTemplateFactory?.Dispose();
            }
        }
    }

#pragma warning disable S107
    private async Task<TemplateProjectContext> ResolveIncludedProjectsAsync(
        GenerationRequest request,
        WorkspaceContext workspace,
        TemplateDocument template,
        ProjectMetadata project,
        ProjectMetadataIndex projectIndex,
        IReadOnlyList<string> includedProjectNames,
        IDictionary<string, TemplateProjectContext> includedProjectCache,
        ICollection<GenerationDiagnostic> diagnostics,
        GenerationPerformanceTrace performanceTrace,
        CancellationToken cancellationToken)
#pragma warning restore S107
    {
        var unresolvedNames = new List<string>();
        var includedProjectPaths = WorkspaceProjectResolver.ResolveProjectPathsByName(
            workspacePath: workspace.RootPath,
            projectNames: includedProjectNames,
            unresolvedNames: unresolvedNames);
        ReportUnresolvedIncludedProjects(template: template, unresolvedNames: unresolvedNames, diagnostics: diagnostics);

        var currentProjectPath = Path.GetFullPath(path: project.ProjectPath);
        var additionalProjectPaths = includedProjectPaths
            .Where(predicate: includedPath => !includedPath.Equals(value: currentProjectPath, comparisonType: StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (additionalProjectPaths.Length == 0)
        {
            return new TemplateProjectContext(Metadata: project, Index: projectIndex);
        }

        var cacheKey = string.Join(
            separator: IncludedProjectCacheKeySeparator,
            values: additionalProjectPaths.Order(comparer: StringComparer.OrdinalIgnoreCase));
        if (includedProjectCache.TryGetValue(key: cacheKey, value: out var cachedContext))
        {
            return cachedContext;
        }

        var includedMetadata = await LoadIncludedProjectMetadataAsync(
            request: request,
            workspace: workspace,
            includedProjectPaths: additionalProjectPaths,
            diagnostics: diagnostics,
            performanceTrace: performanceTrace,
            cancellationToken: cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
        var mergedProject = ProjectMetadataMerger.Merge(project: project, includedProjects: includedMetadata);
        var templateProjectContext = new TemplateProjectContext(
            Metadata: mergedProject,
            Index: ProjectMetadataIndex.Create(metadata: mergedProject));
        includedProjectCache[key: cacheKey] = templateProjectContext;
        return templateProjectContext;
    }

    private async Task<IReadOnlyList<ProjectMetadata>> LoadIncludedProjectMetadataAsync(
        GenerationRequest request,
        WorkspaceContext workspace,
        IReadOnlyList<string> includedProjectPaths,
        ICollection<GenerationDiagnostic> diagnostics,
        GenerationPerformanceTrace performanceTrace,
        CancellationToken cancellationToken)
    {
        var includedMetadata = new List<ProjectMetadata>();
        var loadedProjects = await _metadataProvider.GetMetadataAsync(
            projects: includedProjectPaths
                .Select(selector: includedProjectPath => new ProjectContext(
                    ProjectPath: includedProjectPath,
                    WorkspacePath: workspace.RootPath,
                    TargetFramework: request.Configuration.DefaultTargetFramework,
                    RunFullDiagnostics: request.Mode == GenerationMode.Validate)
                {
                    PerformanceSink = performanceTrace.MetadataSink,
                })
                .ToArray(),
            cancellationToken: cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
        foreach (var included in loadedProjects)
        {
            foreach (var diagnostic in included.Diagnostics)
            {
                diagnostics.Add(item: diagnostic);
            }

            if (included.Diagnostics.Any(predicate: diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
            {
                continue;
            }

            includedMetadata.Add(item: included);
        }

        return includedMetadata;
    }

#pragma warning disable S107
    private async Task PlanAndWriteAsync(
        GenerationRequest request,
        WorkspaceContext templateWorkspace,
        TemplateDocument template,
        TemplateRenderResult renderResult,
        ICollection<GenerationDiagnostic> diagnostics,
        ICollection<GeneratedFile> generatedFiles,
        IDictionary<string, string> plannedOutputPaths,
        GeneratedOutputOwnership? ownership,
        bool perSourceFile,
        TemplatePerformanceStatistics? statistics,
        CancellationToken cancellationToken)
#pragma warning restore S107
    {
        var planningStarted = statistics is null ? 0 : Stopwatch.GetTimestamp();
        var planned = _planner.TryPlan(
                workspace: templateWorkspace,
                template: template,
                outputPath: renderResult.OutputPath,
                content: renderResult.Content,
                fileNameConvention: request.Configuration.Output.FileNameConvention,
                utf8Bom: renderResult.Utf8Bom,
                generatedFile: out var plannedFile,
                diagnostic: out var diagnostic);
        statistics?.RecordPlanning(started: planningStarted);
        if (!planned)
        {
            if (diagnostic is not null)
            {
                diagnostics.Add(item: diagnostic);
            }

            return;
        }

        if (plannedFile is not null)
        {
            ReportDuplicateOutputPath(template: template, plannedFile: plannedFile, diagnostics: diagnostics, plannedOutputPaths: plannedOutputPaths);
            ownership?.Observe(path: plannedFile.Path, perSourceFile: perSourceFile);
            var writingStarted = statistics is null ? 0 : Stopwatch.GetTimestamp();
            var generatedFile = _fileWriter is FileSystemGeneratedFileWriter
                ? await FileSystemGeneratedFileWriter.WriteAsync(
                    file: plannedFile,
                    request: request,
                    statistics: statistics,
                    cancellationToken: cancellationToken).ConfigureAwait(continueOnCapturedContext: false)
                : await _fileWriter.WriteAsync(
                    file: plannedFile,
                    request: request,
                    cancellationToken: cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
            statistics?.RecordWrite(started: writingStarted);
            generatedFiles.Add(item: generatedFile);
        }
    }

    private sealed record SourceFileRenderContext(
        SourceFileMetadata SourceFile,
        ProjectMetadata Project,
        ProjectMetadataIndex MetadataIndex);

    private sealed record TemplateProjectContext(
        ProjectMetadata Metadata,
        ProjectMetadataIndex Index);

    private sealed record TemplateDocumentCacheKey(
        string Path,
        long Length,
        long LastWriteTicks);

    private sealed record TemplateDocumentCacheEntry(
        TemplateDocument Document,
        IReadOnlyList<GenerationDiagnostic> Diagnostics,
        string SourceContent);
}
