namespace Typewriter.Abstractions;

public interface IProjectMetadataProvider
{
    Task<ProjectMetadata> GetMetadataAsync(
        ProjectContext project,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<ProjectMetadata>> GetMetadataAsync(
        IReadOnlyList<ProjectContext> projects,
        CancellationToken cancellationToken);
}
