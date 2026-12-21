using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Prumo.Application.Contributions;
using Prumo.Application.Abstractions;
using Prumo.Application.Explainability;

namespace Prumo.Infrastructure.Ai;

public sealed class GeminiContributionIntelligenceProvider : IContributionIntelligenceProvider
{
    private readonly HttpClient http;
    private readonly AiProviderOptions settings;
    private readonly IAiRequestRateLimiter limiter;
    private readonly TimeProvider timeProvider;
    private readonly string[] models;

    public GeminiContributionIntelligenceProvider(HttpClient http, IOptions<AiProviderOptions> options, IAiRequestRateLimiter limiter, TimeProvider? timeProvider = null)
    {
        this.http = http;
        settings = options.Value;
        models = new[] { settings.ContributionModel, settings.Model, settings.FallbackModel }
            .Where(model => !string.IsNullOrWhiteSpace(model))
            .Select(model => model.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        this.limiter = limiter;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        http.Timeout = TimeSpan.FromMinutes(3);
    }

    private string ContributionModel => models.FirstOrDefault() ?? string.Empty;

    private object CreateReasoningGenerationConfig(object schema) => new
    {
        responseMimeType = "application/json",
        responseJsonSchema = schema,
        thinkingConfig = new { thinkingLevel = "medium" }
    };

    private ContributionIntelligenceMetadata CreateMetadata(string engineVersion, string policyVersion, string promptVersion, string model)
        => new(engineVersion, policyVersion, promptVersion, "Gemini", model, DateTimeOffset.UtcNow)
        {
            ConfiguredModel = ContributionModel,
            FallbackModel = model == ContributionModel ? models.ElementAtOrDefault(1) : model,
            UsedFallback = !string.Equals(model, ContributionModel, StringComparison.OrdinalIgnoreCase)
        };

    public async Task<ContributionIntelligenceResult> EvaluateAsync(Guid portfolioId, decimal amount, IReadOnlyList<ContributionCandidate> candidates, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(settings.ApiKey) || string.IsNullOrWhiteSpace(ContributionModel)) throw new InvalidOperationException("Gemini não configurado para Contribution Intelligence.");
        var prompt = ContributionIntelligencePrompt.Build(portfolioId, amount, candidates);
        var estimatedTokens = AiRequestRateLimiter.EstimateTokens(prompt) + 2000;
        var request = new { contents = new[] { new { parts = new[] { new { text = prompt } } } }, generationConfig = new { responseMimeType = "application/json", responseJsonSchema = Schema } };
        var response = await SendAsync(request, estimatedTokens, ct);
        return Parse(response.Raw, response.Model);
    }

    public async Task<ContributionScenarioSelection> SelectScenarioAsync(Guid portfolioId, decimal contributionAmount, IReadOnlyList<ContributionScenarioOption> scenarios, IReadOnlyList<ContributionCandidate> candidates, InvestorPolicy? investorPolicy = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(settings.ApiKey) || string.IsNullOrWhiteSpace(ContributionModel)) throw new InvalidOperationException("Gemini não configurado para Contribution Intelligence.");
        var prompt = ContributionIntelligencePrompt.BuildScenarioSelection(portfolioId, contributionAmount, scenarios, candidates, investorPolicy ?? InvestorPolicy.Current);
        var estimatedTokens = AiRequestRateLimiter.EstimateTokens(prompt) + 2000;
        var request = new { contents = new[] { new { parts = new[] { new { text = prompt } } } }, generationConfig = new { responseMimeType = "application/json", responseJsonSchema = ScenarioSchema } };
        var response = await SendAsync(request, estimatedTokens, ct);
        var raw = response.Raw;
        using var document = JsonDocument.Parse(raw);
        var text = document.RootElement.GetProperty("candidates")[0].GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString();
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException("Resposta Gemini vazia.");
        var payload = JsonSerializer.Deserialize<ScenarioPayload>(text, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new InvalidOperationException("Resposta Gemini inválida.");
        if (string.IsNullOrWhiteSpace(payload.SelectedScenarioKey)) throw new InvalidOperationException("Resposta Gemini sem scenarioKey.");
        return new(payload.SelectedScenarioKey, payload.Reason ?? string.Empty, payload.Considerations?.ToArray() ?? Array.Empty<string>(), ContributionIntelligenceAvailability.IntelligenceAvailable, CreateMetadata("R17.8", "contribution-scenario", ContributionIntelligencePrompt.Version, response.Model));
    }

    public async Task<AllocationProposal> ProposeAllocationAsync(Guid portfolioId, decimal contributionAmount, IReadOnlyList<ContributionCandidate> candidates, IReadOnlyList<ContributionScenarioOption> deterministicReferences, InvestorPolicy? investorPolicy = null, string? rejectionReason = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(settings.ApiKey) || string.IsNullOrWhiteSpace(ContributionModel)) throw new InvalidOperationException("Gemini não configurado para Contribution Intelligence.");
        var prompt = ContributionIntelligencePrompt.BuildAllocationProposal(portfolioId, contributionAmount, candidates, deterministicReferences, investorPolicy ?? InvestorPolicy.Current, rejectionReason);
        var request = new { contents = new[] { new { parts = new[] { new { text = prompt } } } }, generationConfig = CreateReasoningGenerationConfig(AllocationProposalSchema) };
        var response = await SendAsync(request, AiRequestRateLimiter.EstimateTokens(prompt) + 2000, ct);
        var raw = response.Raw;
        using var document = JsonDocument.Parse(raw);
        var text = document.RootElement.GetProperty("candidates")[0].GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString();
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException("Resposta Gemini vazia.");
        var payload = JsonSerializer.Deserialize<AllocationProposalPayload>(text, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new InvalidOperationException("Resposta Gemini inválida.");
        return new(payload.DecisionType ?? string.Empty,
            payload.Allocations?.Select(x => new AllocationProposalAllocation(new CandidateKey(x.CandidateKey ?? string.Empty), x.Amount)).ToArray() ?? Array.Empty<AllocationProposalAllocation>(),
            InvestorText(payload.Reason), payload.PrimaryFactors?.ToArray() ?? Array.Empty<string>(), payload.Confidence ?? "low",
            ContributionIntelligenceAvailability.IntelligenceAvailable,
            CreateMetadata("R5-ai-allocation-v2", "contribution-allocation", ContributionIntelligencePrompt.AllocationVersion, response.Model))
            { PreserveCapital = payload.PreserveCapital };
    }

    public async Task<AllocationReview> ReviewAllocationAsync(Guid portfolioId, decimal contributionAmount, IReadOnlyList<ContributionCandidate> candidates, IReadOnlyList<ContributionScenarioOption> deterministicReferences, InvestorPolicy investorPolicy, CompositionProjection projection, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(settings.ApiKey) || string.IsNullOrWhiteSpace(ContributionModel)) throw new InvalidOperationException("Gemini não configurado para Contribution Intelligence.");
        var prompt = ContributionIntelligencePrompt.BuildAllocationReview(portfolioId, contributionAmount, candidates, deterministicReferences, investorPolicy, projection);
        var request = new { contents = new[] { new { parts = new[] { new { text = prompt } } } }, generationConfig = CreateReasoningGenerationConfig(AllocationReviewSchema) };
        var response = await SendAsync(request, AiRequestRateLimiter.EstimateTokens(prompt) + 1500, ct);
        var raw = response.Raw;
        using var document = JsonDocument.Parse(raw);
        var text = document.RootElement.GetProperty("candidates")[0].GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString();
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException("Resposta Gemini vazia.");
        var payload = JsonSerializer.Deserialize<AllocationReviewPayload>(text, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new InvalidOperationException("Resposta Gemini inválida.");
        return new(payload.Decision ?? string.Empty,
            payload.Allocations?.Select(item => new AllocationProposalAllocation(new CandidateKey(item.CandidateKey ?? string.Empty), item.Amount)).ToArray() ?? Array.Empty<AllocationProposalAllocation>(),
            InvestorText(payload.Reason),
            payload.Considerations?.ToArray() ?? Array.Empty<string>(),
            ContributionIntelligenceAvailability.IntelligenceAvailable,
            CreateMetadata("R5-ai-allocation-v2", "contribution-composition-review", ContributionIntelligencePrompt.AllocationReviewVersion, response.Model))
            { Support = payload.Support ?? [], PreserveCapital = payload.PreserveCapital };
    }

    private async Task<GeminiResponse> SendAsync(object body, int estimatedTokens, CancellationToken ct)
    {
        for (var i = 0; i < models.Length - 1; i++)
        {
            try
            {
                return await SendModelAsync(models[i], body, estimatedTokens, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && IsTransient(ex))
            {
                // The next model has its own deadline and retry budget.
            }
        }
        return await SendModelAsync(models[^1], body, estimatedTokens, ct);
    }

    private static bool IsTransient(Exception ex)
        => ex is OperationCanceledException
            || ex is HttpRequestException { StatusCode: { } status } && GeminiRetryPolicy.IsTransient(status);

    private async Task<GeminiResponse> SendModelAsync(string model, object body, int estimatedTokens, CancellationToken caller)
    {
        // Bound the queue, backoff and HTTP calls together, independently for each model.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(caller);
        timeout.CancelAfter(http.Timeout);
        var ct = timeout.Token;
        HttpStatusCode lastStatus = HttpStatusCode.ServiceUnavailable;
        var lastRaw = string.Empty;
        for (var attempt = 1; attempt <= GeminiRetryPolicy.MaxAttempts; attempt++)
        {
            {
                using var permit = await limiter.AcquireAsync(estimatedTokens, ct);
                using var message = new HttpRequestMessage(HttpMethod.Post, $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:generateContent") { Content = JsonContent.Create(body) };
                message.Headers.Add("x-goog-api-key", settings.ApiKey);
                using var response = await http.SendAsync(message, ct);
                var raw = await response.Content.ReadAsStringAsync(ct);
                lastStatus = response.StatusCode;
                lastRaw = raw;
                if (response.IsSuccessStatusCode) return new GeminiResponse(raw, model);
            }

            if (!GeminiRetryPolicy.IsTransient(lastStatus) || attempt == GeminiRetryPolicy.MaxAttempts) break;
            await Task.Delay(GeminiRetryPolicy.Delay, timeProvider, ct);
        }

        if (lastStatus != HttpStatusCode.OK) throw new HttpRequestException($"Gemini HTTP {(int)lastStatus}: {TrimError(lastRaw)}", null, lastStatus);
        return new GeminiResponse(lastRaw, model);
    }
    private static ContributionIntelligenceResult Parse(string raw, string model)
    {
        using var document = JsonDocument.Parse(raw); var root = document.RootElement; var text = root.GetProperty("candidates")[0].GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString();
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException("Resposta Gemini vazia.");
        var payload = JsonSerializer.Deserialize<Payload>(text, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new InvalidOperationException("Resposta Gemini inválida.");
        var evaluations = payload.CandidateEvaluations?.Select(x => new ContributionCandidateEvaluation(
            string.IsNullOrWhiteSpace(x.CandidateKey) ? CandidateIdentity.Known(x.AssetId ?? throw new InvalidOperationException("Avaliação Gemini sem candidateKey.")).Key : new CandidateKey(x.CandidateKey),
            x.Rank, x.SuggestedAmount, x.Reason ?? string.Empty, x.Confidence, x.EvidenceReferences?.Select(e => new EvidenceReference(e.Type ?? "unknown", e.ReferenceId ?? string.Empty, e.Label ?? string.Empty, e.Summary)).ToArray() ?? Array.Empty<EvidenceReference>())).ToArray() ?? Array.Empty<ContributionCandidateEvaluation>();
        return new(evaluations, payload.OverallReasoning ?? string.Empty, Enum.TryParse<ContributionIntelligenceAvailability>(payload.IntelligenceAvailability, true, out var availability) ? availability : ContributionIntelligenceAvailability.PartialIntelligence, new("R4-9.0", "contribution", ContributionIntelligencePrompt.Version, "Gemini", model, DateTimeOffset.UtcNow));
    }

    private static string TrimError(string value) => string.IsNullOrWhiteSpace(value) ? "resposta vazia" : value.Length <= 500 ? value : value[..500];
    private sealed record GeminiResponse(string Raw, string Model);

    private sealed record Payload(List<Evaluation>? CandidateEvaluations, string? OverallReasoning, string? IntelligenceAvailability);
    private sealed record ScenarioPayload(string? SelectedScenarioKey, string? Reason, List<string>? Considerations);
    private sealed record AllocationProposalPayload(string? DecisionType, List<AllocationPayload>? Allocations, JsonElement Reason, List<string>? PrimaryFactors, string? Confidence, bool? PreserveCapital);
    private sealed record AllocationReviewPayload(string? Decision, List<AllocationPayload>? Allocations, JsonElement Reason, List<string>? Considerations, AllocationSupport[]? Support, bool? PreserveCapital);

    // Only the Gemini transport separates paragraphs. Keep the public thesis a single string.
    private static string InvestorText(JsonElement reason) => reason.ValueKind switch
    {
        JsonValueKind.Array => string.Join("\n\n", reason.EnumerateArray()
            .Select(p => p.GetString()?.Trim()).Where(p => !string.IsNullOrEmpty(p))),
        JsonValueKind.String => reason.GetString()!,
        JsonValueKind.Undefined or JsonValueKind.Null => string.Empty,
        _ => throw new JsonException("Formato inválido para a conclusão.")
    };

    private static readonly object InvestorParagraphs = new
    {
        type = "array", items = new { type = "string" },
        description = "Cada item é um parágrafo curto. Separe a decisão, os argumentos e as ressalvas quando houver mais de uma ideia."
    };
    private static readonly object PreserveCapital = new
    {
        type = "boolean",
        description = "Indique true apenas se recomendar expressamente em reason reservar parte do aporte por motivo estratégico. Sobras de unidades inteiras e limites financeiros não são reservas estratégicas."
    };
    private sealed record AllocationPayload(string? CandidateKey, decimal Amount);
    private static readonly object ScenarioSchema = new { type = "object", properties = new { selectedScenarioKey = new { type = "string" }, reason = new { type = "string" }, considerations = new { type = "array", items = new { type = "string" } } }, required = new[] { "selectedScenarioKey", "reason", "considerations" } };
    private static readonly object Allocations = new
    {
        type = "array",
        items = new
        {
            type = "object",
            properties = new { candidateKey = new { type = "string" }, amount = new { type = "number", minimum = 0 } },
            required = new[] { "candidateKey", "amount" }
        }
    };

    private static readonly object AllocationProposalSchema = new
    {
        type = "object",
        properties = new
        {
            reason = InvestorParagraphs,
            decisionType = new { type = "string", @enum = new[] { "Allocate", "NoAction" } },
            allocations = Allocations,
            preserveCapital = PreserveCapital,
            primaryFactors = new { type = "array", items = new { type = "string" } },
            confidence = new { type = "string", @enum = new[] { "low", "medium", "high" } }
        },
        required = new[] { "reason", "decisionType", "allocations", "primaryFactors", "confidence" }
    };

    private static readonly object AllocationReviewSchema = new
    {
        type = "object",
        properties = new
        {
            considerations = new { type = "array", items = new { type = "string" } },
            reason = InvestorParagraphs,
            decision = new { type = "string", @enum = new[] { "Confirm", "Revise", "NoAction" } },
            allocations = Allocations,
            preserveCapital = PreserveCapital,
            support = new
            {
                type = "array",
                items = new
                {
                    type = "object",
                    properties = new { ticker = new { type = "string" }, metric = new { type = "string" }, value = new { type = "number" } },
                    required = new[] { "ticker", "metric", "value" }
                }
            }
        },
        required = new[] { "considerations", "reason", "decision", "allocations", "support" }
    };
    private sealed record Evaluation(string? CandidateKey, Guid? AssetId, int Rank, decimal SuggestedAmount, string? Reason, decimal Confidence, List<Evidence>? EvidenceReferences);
    private sealed record Evidence(string? Type, string? ReferenceId, string? Label, string? Summary);
    private static readonly object Schema = new { type = "object", properties = new { candidateEvaluations = new { type = "array", items = new { type = "object", properties = new { candidateKey = new { type = "string" }, rank = new { type = "integer" }, suggestedAmount = new { type = "number", minimum = 0 }, reason = new { type = "string" }, confidence = new { type = "number", minimum = 0, maximum = 1 }, evidenceReferences = new { type = "array", items = new { type = "object", properties = new { type = "string", referenceId = new { type = "string" }, label = new { type = "string" }, summary = new { type = "string" } }, required = new[] { "type", "referenceId", "label" } } } }, required = new[] { "candidateKey", "rank", "suggestedAmount", "reason", "confidence", "evidenceReferences" } } }, overallReasoning = new { type = "string" }, intelligenceAvailability = new { type = "string", @enum = new[] { "IntelligenceAvailable", "PartialIntelligence", "InsufficientIntelligence" } } }, required = new[] { "candidateEvaluations", "overallReasoning", "intelligenceAvailability" } };
}
