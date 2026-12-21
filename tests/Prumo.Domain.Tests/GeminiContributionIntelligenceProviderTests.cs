using Prumo.Application.Contributions;
using Prumo.Domain.Enums;
using Prumo.Infrastructure.Ai;
using Microsoft.Extensions.Options;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Prumo.Domain.Tests;

public sealed class GeminiContributionIntelligenceProviderTests
{
    [Theory]
    [InlineData(17)]
    [InlineData(60)]
    public void Contribution_timeout_is_independent_of_document_timeout(int documentTimeout)
    {
        using var http = new HttpClient();
        var settings = Options.Create(new AiProviderOptions
        {
            ApiKey = "test-key",
            Model = "test-model",
            TimeoutSeconds = documentTimeout
        });

        _ = new GeminiContributionIntelligenceProvider(http, settings, new ImmediateRateLimiter());

        Assert.Equal(TimeSpan.FromMinutes(3), http.Timeout);
    }

    [Fact]
    public async Task TimesOutWhileWaitingForRateLimitPermit()
    {
        using var http = new HttpClient();
        var settings = Options.Create(new AiProviderOptions
        {
            ApiKey = "test-key",
            Model = "test-model"
        });
        var provider = new GeminiContributionIntelligenceProvider(http, settings, new BlockingRateLimiter());
        http.Timeout = TimeSpan.FromMilliseconds(100);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            provider.EvaluateAsync(Guid.NewGuid(), 100m, Array.Empty<ContributionCandidate>(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Proposal_uses_contribution_model_thinking_medium_and_records_fallback_model()
    {
        using var httpHandler = new SequenceHandler(
            new Response(HttpStatusCode.ServiceUnavailable, "{}"),
            new Response(HttpStatusCode.ServiceUnavailable, "{}"),
            new Response(HttpStatusCode.ServiceUnavailable, "{}"),
            new Response(HttpStatusCode.OK, GeminiResponse("{\"decisionType\":\"NoAction\",\"allocations\":[],\"reason\":\"ok\",\"primaryFactors\":[],\"confidence\":\"low\"}")));
        using var http = new HttpClient(httpHandler);
        var settings = Options.Create(new AiProviderOptions
        {
            ApiKey = "test-key",
            Model = "gemini-3.5-flash-lite",
            ContributionModel = "gemini-4-helium",
            FallbackModel = "gemini-3.1-flash-lite"
        });
        var time = new ImmediateTimeProvider();
        var provider = new GeminiContributionIntelligenceProvider(http, settings, new ImmediateRateLimiter(), time);

        var result = await provider.ProposeAllocationAsync(Guid.NewGuid(), 100m, Array.Empty<ContributionCandidate>(), Array.Empty<ContributionScenarioOption>(), ct: TestContext.Current.CancellationToken);

        Assert.Equal("gemini-3.5-flash-lite", result.Metadata.Model);
        Assert.Equal("gemini-4-helium", result.Metadata.ConfiguredModel);
        Assert.Equal("gemini-3.5-flash-lite", result.Metadata.FallbackModel);
        Assert.True(result.Metadata.UsedFallback);
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/models/gemini-4-helium:generateContent", httpHandler.Requests[0].RequestUri!.ToString());
        Assert.Equal(4, httpHandler.Requests.Count);
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/models/gemini-3.5-flash-lite:generateContent", httpHandler.Requests[3].RequestUri!.ToString());
        Assert.Equal(Enumerable.Repeat(TimeSpan.FromSeconds(15), 2), time.Delays);
        using var body = JsonDocument.Parse(httpHandler.Bodies[0]);
        Assert.Equal("medium", body.RootElement.GetProperty("generationConfig").GetProperty("thinkingConfig").GetProperty("thinkingLevel").GetString());
    }

    [Theory]
    [InlineData("gemini-4-helium", "gemini-4-helium")]
    [InlineData("  ", "gemini-3.5-flash-lite")]
    public async Task Review_uses_contribution_model_and_thinking_medium(string configured, string expected)
    {
        using var httpHandler = new SequenceHandler(new Response(HttpStatusCode.OK, GeminiResponse("{\"decision\":\"Confirm\",\"allocations\":[],\"reason\":\"ok\",\"considerations\":[]}")));
        using var http = new HttpClient(httpHandler);
        var settings = Options.Create(new AiProviderOptions
        {
            ApiKey = "test-key",
            Model = "gemini-3.5-flash-lite",
            ContributionModel = configured,
            FallbackModel = "gemini-3.1-flash-lite"
        });
        var provider = new GeminiContributionIntelligenceProvider(http, settings, new ImmediateRateLimiter());

        await provider.ReviewAllocationAsync(Guid.NewGuid(), 100m, Array.Empty<ContributionCandidate>(), Array.Empty<ContributionScenarioOption>(), InvestorPolicy.Current, CompositionProjectionEvaluator.Project(Array.Empty<ContributionCandidate>(), Array.Empty<CandidateAllocation>()), TestContext.Current.CancellationToken);

        Assert.Contains(expected, httpHandler.Requests[0].RequestUri!.ToString());
        using var body = JsonDocument.Parse(httpHandler.Bodies[0]);
        Assert.Equal("medium", body.RootElement.GetProperty("generationConfig").GetProperty("thinkingConfig").GetProperty("thinkingLevel").GetString());
    }

    [Fact]
    public async Task Review_uses_global_fallback_after_both_preferred_models_fail()
    {
        var failures = Enumerable.Repeat(new Response(HttpStatusCode.ServiceUnavailable, "{}"), 6);
        using var handler = new SequenceHandler([.. failures,
            new Response(HttpStatusCode.OK, GeminiResponse("""{"decision":"Confirm","allocations":[]}"""))]);
        using var http = new HttpClient(handler);
        var provider = new GeminiContributionIntelligenceProvider(http, Options.Create(new AiProviderOptions
        {
            ApiKey = "test", ContributionModel = "gemini-4-helium",
            Model = "gemini-3.5-flash-lite", FallbackModel = "gemini-3.1-flash-lite"
        }), new ImmediateRateLimiter(), new ImmediateTimeProvider());

        var result = await provider.ReviewAllocationAsync(Guid.NewGuid(), 100, [], [], InvestorPolicy.Current,
            CompositionProjectionEvaluator.Project([], []), TestContext.Current.CancellationToken);

        Assert.Equal("gemini-3.1-flash-lite", result.Metadata.Model);
        Assert.Equal(result.Metadata.Model, result.Metadata.FallbackModel);
        Assert.Equal(7, handler.Requests.Count);
        Assert.All(handler.Requests.Take(3), r => Assert.Contains("/gemini-4-helium:", r.RequestUri!.AbsolutePath));
        Assert.All(handler.Requests.Skip(3).Take(3), r => Assert.Contains("/gemini-3.5-flash-lite:", r.RequestUri!.AbsolutePath));
        Assert.Contains("/gemini-3.1-flash-lite:", handler.Requests.Last().RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task Timeout_gives_fallback_a_fresh_deadline()
    {
        using var handler = new SequenceHandler(new Response(HttpStatusCode.OK, "", Timeout: true),
            new Response(HttpStatusCode.OK, GeminiResponse("""{"decisionType":"NoAction","allocations":[]}""")));
        using var http = new HttpClient(handler);
        var provider = new GeminiContributionIntelligenceProvider(http, Options.Create(new AiProviderOptions
        {
            ApiKey = "test", ContributionModel = "gemini-4-helium", FallbackModel = "fallback"
        }), new ImmediateRateLimiter());
        http.Timeout = TimeSpan.FromSeconds(1);

        var result = await provider.ProposeAllocationAsync(Guid.NewGuid(), 100, [], [], ct: TestContext.Current.CancellationToken);

        Assert.Equal("fallback", result.Metadata.Model);
        Assert.True(result.Metadata.UsedFallback);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task Caller_cancellation_does_not_start_fallback()
    {
        using var handler = new SequenceHandler(new Response(HttpStatusCode.OK, "", Timeout: true));
        using var http = new HttpClient(handler);
        var provider = new GeminiContributionIntelligenceProvider(http, Options.Create(new AiProviderOptions
        {
            ApiKey = "test", Model = "primary", FallbackModel = "fallback"
        }), new ImmediateRateLimiter());
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var pending = provider.ProposeAllocationAsync(Guid.NewGuid(), 100, [], [], ct: cancellation.Token);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Single(handler.Requests);
    }

    private static string GeminiResponse(string text) => $"{{\"candidates\":[{{\"content\":{{\"parts\":[{{\"text\":{JsonSerializer.Serialize(text)}}}]}}}}]}}";

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, true, 6)]
    [InlineData(HttpStatusCode.RequestTimeout, true, 6)]
    [InlineData(HttpStatusCode.InternalServerError, true, 6)]
    [InlineData(HttpStatusCode.BadGateway, true, 6)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true, 6)]
    [InlineData(HttpStatusCode.GatewayTimeout, true, 6)]
    [InlineData(HttpStatusCode.ServiceUnavailable, false, 3)]
    [InlineData(HttpStatusCode.BadRequest, true, 1)]
    [InlineData(HttpStatusCode.Forbidden, true, 1)]
    public async Task RetriesTransientErrorsThreeTimesPerModel(HttpStatusCode status, bool fallback, int attempts)
    {
        using var handler = new SequenceHandler(new Response(status, "{}"));
        using var http = new HttpClient(handler);
        var time = new ImmediateTimeProvider();
        var provider = new GeminiContributionIntelligenceProvider(http,
            Options.Create(new AiProviderOptions { ApiKey = "test-key", Model = "primary", FallbackModel = fallback ? "fallback" : "" }),
            new ImmediateRateLimiter(), time);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => provider.EvaluateAsync(Guid.NewGuid(), 100m, Array.Empty<ContributionCandidate>(), TestContext.Current.CancellationToken));

        Assert.Equal(status, exception.StatusCode);
        Assert.Equal(attempts, handler.Requests.Count);
        Assert.All(handler.Requests.Take(3), request => Assert.Contains("/primary:", request.RequestUri!.AbsolutePath));
        Assert.All(handler.Requests.Skip(3), request => Assert.Contains("/fallback:", request.RequestUri!.AbsolutePath));
        Assert.Equal(Enumerable.Repeat(TimeSpan.FromSeconds(15), attempts == 6 ? 4 : attempts == 3 ? 2 : 0), time.Delays);
    }

    [Fact]
    public async Task CancellationStopsRetryDelayBeforeFallback()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var handler = new SequenceHandler(new Response(HttpStatusCode.ServiceUnavailable, "{}"));
        using var http = new HttpClient(handler);
        var provider = new GeminiContributionIntelligenceProvider(http,
            Options.Create(new AiProviderOptions { ApiKey = "test-key", Model = "primary", FallbackModel = "fallback" }), new ImmediateRateLimiter());
        cancellation.CancelAfter(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.EvaluateAsync(Guid.NewGuid(), 100m, Array.Empty<ContributionCandidate>(), cancellation.Token));

        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("Confirm", 0, "AAA3", 100)]
    [InlineData("Revise", 100, "BBB11", 100)]
    [InlineData("Revise", 50, "BBB11", 50)]
    [InlineData("NoAction", 0, null, 0)]
    [InlineData("Revise", 110, "AAA3", 100)]
    [InlineData("Revise", 51, "AAA3", 100)]
    public async Task Thesis_reaches_critical_review_and_only_valid_changes_replace_the_proposal(
        string decision, int revisedAmount, string? ticker, int expected)
    {
        var ct = TestContext.Current.CancellationToken;
        var id = Guid.NewGuid();
        var stock = new ContributionCandidate(CandidateIdentity.Known(Guid.NewGuid()), "AAA3", AssetClass.BrazilianStock,
            200, 20, 20, 30, 100, false, [], AssetType.Stock) { UnitPrice = 10 };
        var fund = new ContributionCandidate(CandidateIdentity.Known(Guid.NewGuid()), "BBB11", AssetClass.Fii,
            800, 80, 80, 70, 100, false, [], AssetType.Fii) { UnitPrice = 10 };
        var monitor = new ContributionAssessmentContext("Low", "Monitor", "None", "Renovação pendente", "Risco de vacância", "Monitorar", .9m, []);
        fund = fund with { CandidateIntelligence = CandidateIntelligence.Unavailable(fund) with { Assessments = [monitor] } };
        ContributionCandidate[] candidates = [stock, fund];
        const string thesis = "Prefiro AAA3 pela evolução operacional, embora a dívida tenha subido.\n\n" +
            "BBB11 tem renda mais regular, mas há risco de vacância. Sem vantagem de preço demonstrada.";
        const string objection = "O crescimento operacional não elimina o risco da dívida.";
        var final = decision switch
        {
            "Confirm" => "Mantenho AAA3 pela evolução operacional.\n\n## Riscos\nA dívida subiu.\n\nSem vantagem de preço demonstrada.",
            "Revise" when revisedAmount == 50 => "Prefiro BBB11 pela regularidade da renda. Manteria parte em reserva pelo risco de vacância.",
            "Revise" => "Prefiro BBB11 pela regularidade da renda, apesar da vacância e do peso da classe.",
            _ => "Prefiro aguardar.\n\n## Riscos\nA dívida subiu.\n\nSem vantagem de preço demonstrada."
        };
        var proposalText = JsonSerializer.Serialize(new { reason = thesis.Split("\n\n"), decisionType = "Allocate",
            allocations = new[] { new { candidateKey = stock.CandidateKey.Value, amount = 100 } },
            primaryFactors = new[] { "risk" }, confidence = "medium" });
        var reviewText = JsonSerializer.Serialize(new { considerations = new[] { objection }, reason = final.Split("\n\n"), decision,
            preserveCapital = revisedAmount == 50,
            allocations = new[] { new { candidateKey = fund.CandidateKey.Value, amount = revisedAmount } }.Where(x => x.amount > 0),
            support = Array.Empty<object>() });
        using var handler = new SequenceHandler(new(HttpStatusCode.OK, GeminiResponse(proposalText)),
            new(HttpStatusCode.OK, GeminiResponse(reviewText)));
        using var http = new HttpClient(handler);
        var provider = new GeminiContributionIntelligenceProvider(http, Options.Create(new AiProviderOptions
            { ApiKey = "test", ContributionModel = "test" }), new ImmediateRateLimiter());
        var proposal = await provider.ProposeAllocationAsync(id, 100, candidates, [], ct: ct);
        var initial = AllocationProposalValidator.Validate(proposal, 100, candidates);
        var projection = CompositionProjectionEvaluator.ProjectForReview(candidates, initial, proposal);
        var review = await provider.ReviewAllocationAsync(id, 100, candidates, [], InvestorPolicy.Current, projection, ct);
        Assert.Equal(2, handler.Bodies.Count);
        using var first = JsonDocument.Parse(handler.Bodies[0]);
        using var second = JsonDocument.Parse(handler.Bodies[1]);
        static string Prompt(JsonDocument doc) => doc.RootElement.GetProperty("contents")[0].GetProperty("parts")[0].GetProperty("text").GetString()!;
        static string FirstField(JsonDocument doc) => doc.RootElement.GetProperty("generationConfig").GetProperty("responseJsonSchema")
            .GetProperty("properties").EnumerateObject().First().Name;
        Assert.Equal("reason", FirstField(first));
        Assert.Equal("considerations", FirstField(second));
        Assert.Contains("tese de investimento", Prompt(first));
        var prompt = Prompt(second);
        Assert.Contains("revisor crítico", prompt);
        foreach (var request in new[] { first, second })
        {
            var fields = request.RootElement.GetProperty("generationConfig").GetProperty("responseJsonSchema").GetProperty("properties");
            Assert.Equal("array", fields.GetProperty("reason").GetProperty("type").GetString());
            Assert.Equal("string", fields.GetProperty("reason").GetProperty("items").GetProperty("type").GetString());
            Assert.Equal("boolean", fields.GetProperty("preserveCapital").GetProperty("type").GetString());
        }
        Assert.Equal(final, review.Reason);
        using var data = JsonDocument.Parse(prompt[(prompt.LastIndexOf("\n{", StringComparison.Ordinal) + 1)..]);
        var root = data.RootElement;
        Assert.Equal(thesis, root.GetProperty("originalThesis").GetString());
        Assert.False(JsonSerializer.SerializeToElement(projection).TryGetProperty("OriginalThesis", out _));
        Assert.Equal(2, root.GetProperty("eligibleCandidates").GetArrayLength());
        Assert.Contains("Renovação pendente", prompt);
        Assert.Equal("AAA3", root.GetProperty("proposedAllocation")[0].GetProperty("ticker").GetString());
        Assert.Equal(projection.Impact.ClassDeviationAfter, root.GetProperty("impact").GetProperty("classDeviationAfter").GetDecimal());
        Assert.Equal(objection, Assert.Single(review.Considerations));
        var resolution = AllocationReviewResolver.Resolve(initial, review, 100, candidates);
        Assert.Equal(expected switch { 50 => "StrategicReserve", 0 => "NoAction", _ => null },
            ContributionFinancialContext.BalanceReason(100, candidates, proposal, review, resolution));
        Assert.Equal(revisedAmount is not (110 or 51), resolution.ReviewAccepted);
        Assert.Equal(expected, resolution.FinalAllocations.Sum(x => x.Amount));
        if (ticker != null)
            Assert.Equal(candidates.Single(c => c.Ticker == ticker).CandidateKey, Assert.Single(resolution.FinalAllocations).Key);
        var accepted = resolution.ReviewAccepted ? review : null;
        Assert.Equal(expected == 0 ? "Inconclusive" : "Allocation",
            ContributionFinancialContext.Conclusion(candidates, resolution.FinalAllocations, accepted, DateTimeOffset.UtcNow));
        Assert.Equal(accepted == null ? thesis : final,
            ContributionFinancialContext.QualitativeComparison(accepted?.Reason ?? proposal.Reason));
    }

    private sealed record Response(HttpStatusCode StatusCode, string Body, bool Timeout = false);

    private sealed class SequenceHandler(params Response[] responses) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();
        public List<string> Bodies { get; } = new();
        private int index;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Bodies.Add(request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken));
            var response = responses[Math.Min(index++, responses.Length - 1)];
            if (response.Timeout) await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(response.StatusCode) { Content = new StringContent(response.Body, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class ImmediateRateLimiter : IAiRequestRateLimiter
    {
        public Task<IDisposable> AcquireAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IDisposable>(new Permit());

        private sealed class Permit : IDisposable
        {
            public void Dispose() { }
        }
    }

    private sealed class BlockingRateLimiter : IAiRequestRateLimiter
    {
        public async Task<IDisposable> AcquireAsync(CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new Permit();
        }

        private sealed class Permit : IDisposable
        {
            public void Dispose() { }
        }
    }
}
