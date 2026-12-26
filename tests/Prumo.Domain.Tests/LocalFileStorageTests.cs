using Prumo.Application.Abstractions;
using System.Text;
using Prumo.Infrastructure.Storage;

namespace Prumo.Domain.Tests;

public sealed class LocalFileStorageTests
{
    [Fact]
    public async Task Shared_extraction_handles_concurrency_corruption_replacement_and_retention()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), $"prumo-storage-{Guid.NewGuid():N}");
        try
        {
            var api = new LocalFileStorage(root);
            var worker = new LocalFileStorage(root);
            var id = Guid.NewGuid();
            var file = await worker.SaveAsync(id, new MemoryStream("original"u8.ToArray()), "pdf", ct);
            var extractor = new CountingExtractor();
            var requests = await Task.WhenAll(worker.ExtractTextAsync(file.Path, file.Hash, extractor, ct),
                api.ExtractTextAsync(file.Path, file.Hash, extractor, ct));
            Assert.All(requests, r => Assert.Equal("original", r.Text));
            Assert.Equal(1, extractor.Count);
            Assert.Empty(await worker.DeleteUnreferencedAsync(new HashSet<string> { file.Path }, TimeSpan.Zero, ct));
            var sidecar = Assert.Single(Directory.GetFiles(root), path => path != file.Path);
            await File.WriteAllTextAsync(sidecar, "{", ct);
            Assert.Equal("original", (await api.ExtractTextAsync(file.Path, file.Hash, extractor, ct)).Text);
            Assert.Equal(2, extractor.Count);
            var next = await worker.SaveAsync(id, new MemoryStream("new"u8.ToArray()), "pdf", ct);
            Assert.Equal("new", (await api.ExtractTextAsync(next.Path, next.Hash, extractor, ct)).Text);
            Assert.Equal(3, extractor.Count);
            await worker.DeleteAsync(next.Path, ct);
            Assert.Empty(Directory.GetFiles(root));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private sealed class CountingExtractor : IPdfTextExtractor
    {
        private int count;
        public int Count => count;
        public async Task<PdfTextExtractionResult> ExtractAsync(Stream pdf, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref count);
            await Task.Delay(50, cancellationToken);
            using var reader = new StreamReader(pdf);
            return new(true, await reader.ReadToEndAsync(cancellationToken), null);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_save_never_publishes_partial_content(bool existingFile)
    {
        var root = Path.Combine(Path.GetTempPath(), $"prumo-storage-{Guid.NewGuid():N}");
        try
        {
            var storage = new LocalFileStorage(root);
            var id = Guid.NewGuid();
            var path = Path.Combine(root, $"{id:N}.pdf");
            if (existingFile) await storage.SaveAsync(id, new MemoryStream("original"u8.ToArray()), "pdf", TestContext.Current.CancellationToken);

            await Assert.ThrowsAsync<IOException>(() => storage.SaveAsync(id, new BrokenStream(), "pdf", TestContext.Current.CancellationToken));

            if (existingFile) Assert.Equal("original", await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
            else Assert.False(File.Exists(path));
            Assert.Equal(existingFile ? 1 : 0, Directory.GetFiles(root).Length);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Storage_rejects_paths_outside_its_root_and_invalid_extensions()
    {
        var root = Path.Combine(Path.GetTempPath(), $"prumo-storage-{Guid.NewGuid():N}");
        var outside = root + "-outside.txt";
        try
        {
            var storage = new LocalFileStorage(root);
            await File.WriteAllTextAsync(outside, "keep", TestContext.Current.CancellationToken);
            await Assert.ThrowsAsync<ArgumentException>(() => storage.OpenReadAsync(outside, TestContext.Current.CancellationToken));
            await Assert.ThrowsAsync<ArgumentException>(() => storage.DeleteAsync(outside, TestContext.Current.CancellationToken));
            await Assert.ThrowsAsync<ArgumentException>(() => storage.SaveAsync(Guid.NewGuid(), new MemoryStream(), "pdf/../../outside", TestContext.Current.CancellationToken));
            Assert.Equal("keep", await File.ReadAllTextAsync(outside, TestContext.Current.CancellationToken));
        }
        finally { File.Delete(outside); Directory.Delete(root, recursive: true); }
    }

    private sealed class BrokenStream : MemoryStream
    {
        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            await destination.WriteAsync("partial"u8.ToArray(), cancellationToken);
            throw new IOException("Interrupted download");
        }
    }

    [Fact]
    public async Task SaveAsyncFechaOArquivoAntesDeMoverEPermiteReaberturaImediata()
    {
        var rootPath = Path.Combine(Path.GetTempPath(), $"prumo-storage-{Guid.NewGuid():N}");
        var documentId = Guid.NewGuid();
        var content = Encoding.UTF8.GetBytes("arquivo de teste");

        try
        {
            var storage = new LocalFileStorage(rootPath);
            await using var input = new MemoryStream(content);

            var storedFile = await storage.SaveAsync(documentId, input, "pdf", TestContext.Current.CancellationToken);

            await using var reopened = await storage.OpenReadAsync(storedFile.Path, TestContext.Current.CancellationToken);
            using var reader = new MemoryStream();
            await reopened.CopyToAsync(reader, TestContext.Current.CancellationToken);

            Assert.Equal(content, reader.ToArray());
            Assert.False(string.IsNullOrWhiteSpace(storedFile.Hash));
        }
        finally
        {
            if (Directory.Exists(rootPath))
            {
                Directory.Delete(rootPath, recursive: true);
            }
        }
    }
}
