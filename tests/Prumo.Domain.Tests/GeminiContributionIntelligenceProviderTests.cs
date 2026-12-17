using Prumo.Application.Contributions;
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
            ContributionModel = "gemini-4-hydrogen",
            FallbackModel = "gemini-3.1-flash-lite"
        });
        var time = new ImmediateTimeProvider();
        var provider = new GeminiContributionIntelligenceProvider(http, settings, new ImmediateRateLimiter(), time);

        var result = await provider.ProposeAllocationAsync(Guid.NewGuid(), 100m, Array.Empty<ContributionCandidate>(), Array.Empty<ContributionScenarioOption>(), ct: TestContext.Current.CancellationToken);

        Assert.Equal("gemini-3.5-flash-lite", result.Metadata.Model);
        Assert.Equal("gemini-4-hydrogen", result.Metadata.ConfiguredModel);
        Assert.Equal("gemini-3.5-flash-lite", result.Metadata.FallbackModel);
        Assert.True(result.Metadata.UsedFallback);
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/models/gemini-4-hydrogen:generateContent", httpHandler.Requests[0].RequestUri!.ToString());
        Assert.Equal(4, httpHandler.Requests.Count);
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/models/gemini-3.5-flash-lite:generateContent", httpHandler.Requests[3].RequestUri!.ToString());
        Assert.Equal(Enumerable.Repeat(TimeSpan.FromSeconds(15), 2), time.Delays);
        using var body = JsonDocument.Parse(httpHandler.Bodies[0]);
        Assert.Equal("medium", body.RootElement.GetProperty("generationConfig").GetProperty("thinkingConfig").GetProperty("thinkingLevel").GetString());
    }

    [Theory]
    [InlineData("gemini-4-hydrogen", "gemini-4-hydrogen")]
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
            ApiKey = "test", ContributionModel = "gemini-4-hydrogen",
            Model = "gemini-3.5-flash-lite", FallbackModel = "gemini-3.1-flash-lite"
        }), new ImmediateRateLimiter(), new ImmediateTimeProvider());

        var result = await provider.ReviewAllocationAsync(Guid.NewGuid(), 100, [], [], InvestorPolicy.Current,
            CompositionProjectionEvaluator.Project([], []), TestContext.Current.CancellationToken);

        Assert.Equal("gemini-3.1-flash-lite", result.Metadata.Model);
        Assert.Equal(result.Metadata.Model, result.Metadata.FallbackModel);
        Assert.Equal(7, handler.Requests.Count);
        Assert.All(handler.Requests.Take(3), r => Assert.Contains("/gemini-4-hydrogen:", r.RequestUri!.AbsolutePath));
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
            ApiKey = "test", ContributionModel = "gemini-4-hydrogen", FallbackModel = "fallback"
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
