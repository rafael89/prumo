using System.Text.Json;
using Prumo.Application.Abstractions;

namespace Prumo.Infrastructure.Storage;

public sealed partial class LocalFileStorage
{
    // Increment the version when the extraction rules change.
    private const int ExtractionVersion = 1;
    private const string ExtractionSuffix = ".extraction.json";
    private const int MaxBytes = 2 * 1024 * 1024;
    private sealed record Extraction(int Version, string Hash, string Text);

    public async Task<PdfTextExtractionResult> ExtractTextAsync(string path, string? fileHash, IPdfTextExtractor extractor, CancellationToken ct)
    {
        await using var input = await OpenReadAsync(path, ct);
        if (string.IsNullOrWhiteSpace(fileHash)) return await extractor.ExtractAsync(input, ct);

        // Both processes share this volume. An exclusive handle also releases on process exit.
        var cachePath = ResolveStoragePath(path + ExtractionSuffix);
        await using var cache = await TryOpenExtractionAsync(cachePath, ct);
        if (cache is null) return await extractor.ExtractAsync(input, ct);
        try
        {
            if (cache.Length is > 0 and <= MaxBytes
                && await JsonSerializer.DeserializeAsync<Extraction>(cache, cancellationToken: ct) is { Version: ExtractionVersion } entry
                && entry.Hash == fileHash && !string.IsNullOrWhiteSpace(entry.Text))
                return new(true, entry.Text, null);
        }
        catch (Exception ex) when (ex is JsonException or IOException) { /* Rebuild incomplete entries. */ }

        var result = await extractor.ExtractAsync(input, ct);
        if (!result.Succeeded || string.IsNullOrWhiteSpace(result.Text) || result.Text.Length > MaxBytes) return result;
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new Extraction(ExtractionVersion, fileHash, result.Text));
            if (bytes.Length <= MaxBytes)
            {
                cache.SetLength(0);
                cache.Position = 0;
                await cache.WriteAsync(bytes, ct);
                await cache.FlushAsync(ct);
            }
        }
        catch (IOException) { /* A cache write must not discard a successful extraction. */ }
        return result;
    }

    private static async Task<FileStream?> TryOpenExtractionAsync(string path, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 8192, useAsync: true);
            }
            catch (IOException) when (attempt < 40) { await Task.Delay(50, ct); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }
    }

    private void RemoveExtraction(string source)
    {
        try { File.Delete(ResolveStoragePath(source + ExtractionSuffix)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Maintenance removes orphans. */ }
    }
}
