using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Prumo.Application.Abstractions;

namespace Prumo.Infrastructure.Documents;

public interface IPdfOcr
{
    Task<PdfTextExtractionResult> ExtractAsync(ReadOnlyMemory<byte> pdf, int pageCount, CancellationToken cancellationToken);
}

public sealed class TesseractPdfOcr : IPdfOcr
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);

    public async Task<PdfTextExtractionResult> ExtractAsync(ReadOnlyMemory<byte> pdf, int pageCount, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Timeout);
        var token = deadline.Token;
        var workDirectory = Directory.CreateTempSubdirectory("prumo-ocr-");

        try
        {
            var pdfPath = Path.Combine(workDirectory.FullName, "document.pdf");
            var imagePrefix = Path.Combine(workDirectory.FullName, "page");
            var imagePath = imagePrefix + ".png";
            await File.WriteAllBytesAsync(pdfPath, pdf, token);

            var text = new StringBuilder();
            for (var page = 1; page <= pageCount; page++)
            {
                var pageNumber = page.ToString(CultureInfo.InvariantCulture);
                await RunAsync("pdftoppm",
                    ["-f", pageNumber, "-l", pageNumber, "-singlefile", "-cropbox", "-scale-to", "3000", "-gray", "-png", pdfPath, imagePrefix],
                    token);
                if (!File.Exists(imagePath))
                    return new(false, string.Empty, $"O OCR não conseguiu renderizar a página {page} do PDF.");

                var pageText = await RunAsync("tesseract", [imagePath, "stdout", "-l", "por", "--dpi", "250"], token);
                text.AppendLine(pageText.Trim());
                File.Delete(imagePath);
            }

            return new(true, text.ToString(), null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(false, string.Empty, "O OCR do PDF excedeu o tempo limite de 3 minutos.");
        }
        catch (Win32Exception exception)
        {
            return new(false, string.Empty, $"Não foi possível iniciar o OCR do PDF. {exception.Message}");
        }
        finally
        {
            workDirectory.Delete(recursive: true);
        }
    }

    private static async Task<string> RunAsync(string executable, string[] arguments, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var startInfo = new ProcessStartInfo(executable)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);
        startInfo.Environment["OMP_THREAD_LIMIT"] = "1";

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Não foi possível iniciar {executable} para o OCR do PDF.");
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var drainError = process.StandardError.BaseStream.CopyToAsync(Stream.Null, cancellationToken);
            await Task.WhenAll(output, drainError, process.WaitForExitAsync(cancellationToken));
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"{executable} falhou durante o OCR do PDF (código {process.ExitCode}).");

            return await output;
        }
        finally
        {
            if (!process.HasExited)
            {
                try
                {
                    process.Kill();
                }
                catch (InvalidOperationException) when (process.HasExited)
                {
                }
                await process.WaitForExitAsync();
            }
        }
    }
}
