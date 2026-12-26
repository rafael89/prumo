namespace Prumo.Application.Abstractions;

public interface IFileStorage
{
    Task<bool> ExistsAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(!string.IsNullOrWhiteSpace(path) && File.Exists(path));
    }
    Task<StoredFile> SaveAsync(Guid documentId, Stream content, string extension, CancellationToken cancellationToken = default);
    Task<Stream> OpenReadAsync(string path, CancellationToken cancellationToken = default);
    // A null hash explicitly disables persistent reuse.
    async Task<PdfTextExtractionResult> ExtractTextAsync(string path, string? fileHash, IPdfTextExtractor extractor, CancellationToken ct)
    {
        await using var stream = await OpenReadAsync(path, ct);
        return await extractor.ExtractAsync(stream, ct);
    }

    Task DeleteAsync(string path, CancellationToken cancellationToken = default) => Task.CompletedTask;
    Task<IReadOnlyList<string>> DeleteUnreferencedAsync(IReadOnlySet<string> referencedPaths, TimeSpan minimumAge, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
}

public sealed record StoredFile(string Path, string Hash);
