using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Prumo.Application.PortfolioImports;
using Prumo.Infrastructure.Documents;
using Prumo.Worker;

namespace Prumo.Domain.Tests;

public sealed class DocumentDownloadWorkerTests
{
    private const string CvmPublishedUrl = "https://www.rad.cvm.gov.br/ENET/frmDownloadDocumento.aspx?Tela=ext&descTipo=IPE&numProtocolo=1556090&numSequencia=1080796&numVersao=1";
    private const string CvmDownloadPage = """
        <!DOCTYPE html><html><head><link href="App_Themes/CVM/Calendar/Skins/CVM/Calendar.css" rel="stylesheet" />
        <title>ENET Download de Documento</title></head><body><form id="form1"></form></body></html>
        """;
    private const string OfficialHtml = """
        <html><body><h1>Companhia de Exemplo S.A.</h1><p>CNPJ 17.344.597/0001-94</p>
        <p>Comunicado aos acionistas sobre os dividendos intercalares referentes ao primeiro semestre.</p></body></html>
        """;

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Recupera520ComNovaRequisicaoEPreservaHeaders(int failures)
    {
        using var handler = new DownloadHandler(failures);
        using var client = new HttpClient(handler);
        using var fixture = new Fixture();

        var result = await fixture.Worker.DownloadPayloadAsync(client, Guid.NewGuid(),
            "https://fnet.bmfbovespa.com.br/fnet/publico/downloadDocumento?id=123", TestContext.Current.CancellationToken);

        Assert.Equal(DocumentPayloadKind.Pdf, result.Kind);
        Assert.Equal(failures + 1, handler.Requests.Count);
        Assert.Equal(handler.Requests.Count, handler.Requests.Distinct().Count());
        Assert.All(handler.Headers, headers =>
        {
            Assert.Contains("application/pdf", headers.Accept);
            Assert.Contains("exibirDocumento?id=123&cvm=true", headers.Referer);
            Assert.Contains("Mozilla/5.0", headers.UserAgent);
        });
    }

    [Theory]
    [InlineData(520, 3)]
    [InlineData(404, 1)]
    public async Task PropagaFalhaComContextoERetentativasLimitadas(int status, int expectedRequests)
    {
        using var handler = new DownloadHandler(int.MaxValue, status);
        using var client = new HttpClient(handler);
        using var fixture = new Fixture();
        var documentId = Guid.NewGuid();

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => fixture.Worker.DownloadPayloadAsync(
            client, documentId, "https://example.com/document?secret=hidden", TestContext.Current.CancellationToken));

        Assert.Equal((HttpStatusCode)status, exception.StatusCode);
        Assert.Equal(expectedRequests, handler.Requests.Count);
        Assert.Contains(documentId.ToString(), exception.Message);
        Assert.Contains("example.com", exception.Message);
        Assert.DoesNotContain("secret", exception.Message);
    }

    [Theory]
    [InlineData("https://example.com/document")]
    [InlineData(CvmPublishedUrl)]
    public async Task CancelamentoInterrompeRetentativa(string downloadUrl)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var handler = new DownloadHandler(int.MaxValue, onFailure: cts.Cancel);
        using var client = new HttpClient(handler);
        using var fixture = new Fixture();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Worker.DownloadPayloadAsync(
            client, Guid.NewGuid(), downloadUrl, cts.Token));

        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task UsaConsultaCvmComFallbackSeHouverFalhaHttp(int failures)
    {
        using var handler = new DownloadHandler(failures, status: 404);
        using var client = new HttpClient(handler);
        using var fixture = new Fixture();
        var result = await fixture.Worker.DownloadPayloadAsync(client, Guid.NewGuid(), CvmPublishedUrl, TestContext.Current.CancellationToken);

        Assert.Equal(DocumentPayloadKind.Pdf, result.Kind);
        Assert.Equal(failures + 1, handler.Requests.Count);
        var consultation = handler.Requests[0].RequestUri!;
        Assert.Equal("/ENETCONSULTA/frmDownloadDocumento.aspx", consultation.AbsolutePath);
        Assert.Contains("Tela=99", consultation.Query);
        Assert.Contains("numProtocolo=1556090", consultation.Query);
        if (failures > 0) Assert.Equal(new Uri(CvmPublishedUrl), handler.Requests[1].RequestUri);
    }

    [Theory]
    [InlineData(CvmDownloadPage, null)]
    [InlineData(OfficialHtml, "https://www.rad.cvm.gov.br/ENETCONSULTA/Shared/Login.aspx?ValidSession=0")]
    [InlineData(OfficialHtml, "https://example.com/redirect")]
    [InlineData("", null)]
    [InlineData("abc", null)]
    public async Task TentaEnderecoPublicadoQuandoConsultaCvmRetornaHttp200SemDocumento(string body, string? finalUrl)
    {
        using var handler = new DownloadHandler(0, createResponse: requestCount => requestCount == 1
            ? HtmlResponse(body, finalUrl)
            : HtmlResponse(OfficialHtml));
        using var client = new HttpClient(handler);
        using var fixture = new Fixture();

        var result = await fixture.Worker.DownloadPayloadAsync(client, Guid.NewGuid(), CvmPublishedUrl, TestContext.Current.CancellationToken);

        Assert.Equal(DocumentPayloadKind.Html, result.Kind);
        Assert.Equal(OfficialHtml, Encoding.UTF8.GetString(result.Payload));
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(new Uri(CvmPublishedUrl), handler.Requests[1].RequestUri);
    }

    [Fact]
    public async Task InformaRotaFinalSemExporQueryOuCorpoQuandoCvmNaoEntregaDocumento()
    {
        using var handler = new DownloadHandler(0, createResponse: requestCount => requestCount == 1
            ? HtmlResponse(CvmDownloadPage)
            : HtmlResponse(CvmDownloadPage, "https://www.rad.cvm.gov.br/ENET/Shared/Login.aspx?secret=hidden"));
        using var client = new HttpClient(handler);
        using var fixture = new Fixture();

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Worker.DownloadPayloadAsync(
            client, Guid.NewGuid(), CvmPublishedUrl, TestContext.Current.CancellationToken));

        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("/ENET/Shared/Login.aspx", exception.Message);
        Assert.Contains("HTTP 200", exception.Message);
        Assert.Contains("text/html", exception.Message);
        Assert.DoesNotContain("secret", exception.Message);
        Assert.DoesNotContain("<!DOCTYPE", exception.Message);
    }

    [Fact]
    public async Task ConsultaCvmJaNormalizadaNaoDisparaUmaRequisicaoDuplicada()
    {
        using var handler = new DownloadHandler(0, createResponse: _ => HtmlResponse(CvmDownloadPage));
        using var client = new HttpClient(handler);
        using var fixture = new Fixture();
        const string consultationUrl = "https://www.rad.cvm.gov.br/ENETCONSULTA/frmDownloadDocumento.aspx?CodigoInstituicao=1&Tela=99&descTipo=IPE&numProtocolo=1556090";

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Worker.DownloadPayloadAsync(
            client, Guid.NewGuid(), consultationUrl, TestContext.Current.CancellationToken));

        Assert.Equal(new Uri(consultationUrl), Assert.Single(handler.Requests).RequestUri);
    }

    [Fact]
    public async Task UsaEnderecoPublicadoQuandoCorpoDaConsultaCvmTrava()
    {
        using var handler = new DownloadHandler(0, createResponse: count => count == 1
            ? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new TestContent((_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token))
            }
            : HtmlResponse(OfficialHtml));
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(2) };
        using var fixture = new Fixture();

        var result = await fixture.Worker.DownloadPayloadAsync(client, Guid.NewGuid(), CvmPublishedUrl, TestContext.Current.CancellationToken);

        Assert.Equal(DocumentPayloadKind.Html, result.Kind);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(new Uri(CvmPublishedUrl), handler.Requests[1].RequestUri);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task LimitaEsperaPorCabecalhosEmCadaRotaCvm(int stalledRequests)
    {
        using var handler = new DownloadHandler(0, stalledHeaders: stalledRequests);
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
        using var fixture = new Fixture(new JobProcessingOptions { DownloadHeadersTimeout = TimeSpan.FromMilliseconds(100) });
        var id = Guid.NewGuid();
        var download = fixture.Worker.DownloadPayloadAsync(client, id, CvmPublishedUrl, TestContext.Current.CancellationToken);
        if (stalledRequests == 1)
        {
            Assert.Equal(DocumentPayloadKind.Pdf, (await download).Kind);
        }
        else
        {
            var error = await Assert.ThrowsAsync<TimeoutException>(() => download);
            Assert.Contains(id.ToString(), error.Message);
            Assert.Contains("host=www.rad.cvm.gov.br", error.Message);
            Assert.Contains("rota=/ENET/frmDownloadDocumento.aspx", error.Message);
            Assert.Contains("etapa=cabeçalhos", error.Message);
            Assert.DoesNotContain("numProtocolo", error.Message);
        }
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(new Uri(CvmPublishedUrl), handler.Requests[1].RequestUri);
    }

    [Fact]
    public async Task PreservaTimeoutDaConsultaQuandoEnderecoPublicadoRetornaPaginaSemDocumento()
    {
        using var handler = new DownloadHandler(0, createResponse: _ => HtmlResponse(CvmDownloadPage), stalledHeaders: 1);
        using var client = new HttpClient(handler);
        using var fixture = new Fixture(new JobProcessingOptions { DownloadHeadersTimeout = TimeSpan.FromMilliseconds(100) });

        var error = await Assert.ThrowsAsync<TimeoutException>(() => fixture.Worker.DownloadPayloadAsync(
            client, Guid.NewGuid(), CvmPublishedUrl, TestContext.Current.CancellationToken));

        Assert.Contains("rota=/ENETCONSULTA/frmDownloadDocumento.aspx", error.Message);
        Assert.Contains("InvalidDataException", error.Message);
        Assert.DoesNotContain("numProtocolo", error.Message);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task Cancels_a_stalled_body_after_receiving_headers()
    {
        using var handler = new DownloadHandler(0, createResponse: _ => new(HttpStatusCode.OK)
        {
            Content = new TestContent((_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token))
        });
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(1) };
        using var fixture = new Fixture();

        var error = await Assert.ThrowsAsync<TimeoutException>(() => fixture.Worker.DownloadPayloadAsync(
            client, Guid.NewGuid(), "https://example.test/document.pdf", TestContext.Current.CancellationToken));
        Assert.Contains("etapa=corpo", error.Message);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Rejects_an_oversized_body_without_content_length()
    {
        using var handler = new DownloadHandler(0, createResponse: _ => new(HttpStatusCode.OK)
        {
            Content = new TestContent(async (stream, token) =>
            {
                var chunk = new byte[1024 * 1024];
                for (var index = 0; index < 51; index++) await stream.WriteAsync(chunk, token);
            })
        });
        using var client = new HttpClient(handler);
        using var fixture = new Fixture();

        await Assert.ThrowsAsync<HttpRequestException>(() => fixture.Worker.DownloadPayloadAsync(
            client, Guid.NewGuid(), "https://example.test/document.pdf", TestContext.Current.CancellationToken));
    }

    private sealed class TestContent(Func<Stream, CancellationToken, Task> write) : HttpContent
    {
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => write(stream, CancellationToken.None);
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
            => write(stream, cancellationToken);
    }

    private static HttpResponseMessage HtmlResponse(string body, string? finalUrl = null) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "text/html"),
        RequestMessage = finalUrl is null ? null : new HttpRequestMessage(HttpMethod.Get, finalUrl)
    };

    private sealed class DownloadHandler(int failures, int status = 520, Action? onFailure = null,
        Func<int, HttpResponseMessage>? createResponse = null, int stalledHeaders = 0) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<(string Accept, string Referer, string UserAgent)> Headers { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (Requests.Count <= stalledHeaders) await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            Headers.Add((request.Headers.Accept.ToString(), request.Headers.Referrer?.ToString() ?? "", request.Headers.UserAgent.ToString()));
            var failed = Requests.Count <= failures;
            if (failed)
            {
                onFailure?.Invoke();
                return new HttpResponseMessage((HttpStatusCode)status);
            }

            return createResponse?.Invoke(Requests.Count) ?? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent("%PDF-1.7"u8.ToArray())
            };
        }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly ServiceProvider services = new ServiceCollection().BuildServiceProvider();
        private readonly WorkerMetrics metrics = new();
        public DocumentDownloadWorker Worker { get; }

        public Fixture(JobProcessingOptions? options = null) => Worker = new DocumentDownloadWorker(services.GetRequiredService<IServiceScopeFactory>(),
            new ClientFactory(), Options.Create(options ?? new JobProcessingOptions()), NullLogger<DocumentDownloadWorker>.Instance,
            metrics, Options.Create(new DocumentRetentionOptions()));

        public void Dispose()
        {
            Worker.Dispose();
            metrics.Dispose();
            services.Dispose();
        }
    }

    private sealed class ClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new NotSupportedException();
    }
}
