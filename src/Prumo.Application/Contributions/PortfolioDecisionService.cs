using Prumo.Application.Abstractions;
using Prumo.Domain.Enums;

namespace Prumo.Application.Contributions;

public enum PortfolioDecisionType { ReinforceExisting, AddNewAsset, SplitContribution, NoAction }
public enum ContributionRebalanceMode { Required, Maintenance }
public sealed record PortfolioNeed(AssetClass AssetClass, decimal CurrentPercentage, decimal TargetPercentage, decimal GapPercentagePoints);
public enum CandidateStructuralFit { DirectlyAddressesPrimaryNeed, AddressesPrimaryNeedButWorsensConcentration, AddressesSecondaryNeedOnly, Neutral, StructurallyInferior, InsufficientExposureContext }
public sealed record IntegratedDecisionEvidence(string PrimaryNeed, decimal PrimaryNeedImprovement, CandidateStructuralFit StructuralFit, string ConcentrationEffect, string SecondaryExposureEffect, string QualityContext, string ValuationContext, string RecentContributionContext, string DecisiveFactor, string? AlternativeComparisonReason);
public sealed record ContributionScenario(IReadOnlyList<CandidateAllocation> Allocations, decimal DeviationBefore, decimal DeviationAfter, decimal Improvement, IReadOnlyList<string> Reasons, PortfolioExposureSummary? ExposureAfter = null, IReadOnlyList<PortfolioExposureImpact>? ExposureImpacts = null);
public sealed record PortfolioDecision(PortfolioDecisionType DecisionType, decimal ContributionAmount, PortfolioNeed? PrimaryNeed, ContributionScenario? RecommendedScenario, IReadOnlyList<ContributionScenario> AlternativeScenarios, IReadOnlyList<string> Reasons, IReadOnlyList<string> MissingData, IReadOnlyList<MultidimensionalPortfolioNeed>? SecondaryNeeds = null, PortfolioExposureSummary? ExposureSummary = null, IReadOnlyList<CandidateFinancialEvaluation>? FinancialEvaluations = null, IntegratedDecisionEvidence? DecisionEvidence = null)
{
    public IReadOnlyList<PortfolioStructuralNeed> StructuralNeeds { get; init; } = Array.Empty<PortfolioStructuralNeed>();
    public int EvaluatedCompositions { get; init; }
    public ContributionRebalanceMode RebalanceMode { get; init; } = ContributionRebalanceMode.Required;
}

public sealed class PortfolioDecisionService
{
    public PortfolioDecision DecideDeterministically(decimal amount, IReadOnlyList<ContributionCandidate> candidates, InvestorPolicy? investorPolicy = null, ContributionPlanningContext? planning = null)
    {
        candidates ??= Array.Empty<ContributionCandidate>();
        investorPolicy ??= InvestorPolicy.Current;
        var exposure = PortfolioExposureAggregator.Aggregate(candidates);
        var secondary = PortfolioExposureAggregator.DetectNeeds(candidates, exposure);
        var structuralNeeds = PortfolioExposureAggregator.DetectStructuralNeeds(candidates, exposure);
        var financial = candidates.Where(x => x.Identity.AssetId is not null).Select(x => CandidateFinancialEvaluator.Evaluate(x.Identity.AssetId!.Value, x.AssetType, x.FinancialSnapshot, x.AnalysisAt)).ToArray();
        var needs = candidates.GroupBy(x => x.AssetClass)
            .Select(g => { var first = g.First(); return new PortfolioNeed(g.Key, first.CurrentClassWeight, first.TargetClassWeight, first.TargetClassWeight - first.CurrentClassWeight); })
            .Where(x => x.GapPercentagePoints > 2m).OrderByDescending(x => x.GapPercentagePoints).ThenBy(x => x.AssetClass.ToString(), StringComparer.Ordinal).ToArray();
        var mode = needs.Length == 0 ? ContributionRebalanceMode.Maintenance : ContributionRebalanceMode.Required;
        var search = ContributionOptimizer.Optimize(amount, candidates, financial, investorPolicy);
        if (search.Plans.Count == 0)
            return NoAction(amount, "Nenhuma compra elegível cabe nos limites disponíveis.", secondary, exposure, MissingData(exposure), financial)
                with { StructuralNeeds = structuralNeeds, RebalanceMode = mode, PrimaryNeed = needs.FirstOrDefault() };

        var plans = search.Plans.ToArray();
        // Use the six-month path only to break a near tie, never to override
        // blocks, today's ceilings, or a materially superior current composition.
        var usedOutlook = false;
        if (planning?.Pace.MonthlyAmount is > 0 && plans.Length > 1)
        {
            var byKey = candidates.ToDictionary(x => x.CandidateKey);
            var best = plans[0];
            var paths = plans.Where(p => p.Cost <= best.Cost + .25m)
                .Select(p => (Plan: p, Path: ContributionPlanning.Project(planning, p.Allocations
                    .Select(a => new PlannedClassAmount(byKey[a.Key].AssetClass, a.Amount)).ToArray()))).ToArray();
            var preferred = paths.Where(x => x.Path.InitialDeviation <= paths[0].Path.InitialDeviation)
                .OrderBy(x => x.Path.Months.Sum(m => m.Deviation)).First().Plan;
            var index = Array.IndexOf(plans, preferred);
            usedOutlook = index > 0;
            if (usedOutlook) (plans[0], plans[index]) = (plans[index], plans[0]);
        }
        // Relative multiples are only comparable for tied single-asset alternatives
        // of the same sector. Never use one leg to price an entire basket.
        if (!usedOutlook && plans[0].Allocations.Count == 1)
        {
            for (var i = 1; i < plans.Length; i++)
            {
                if (plans[i].Cost != plans[0].Cost || plans[i].Allocations.Count != 1
                    || plans[i].Allocations[0].Amount != plans[0].Allocations[0].Amount) continue;
                if (CompareRelativeValuation(candidates, financial, plans[i].Allocations[0], plans[0].Allocations[0]) < 0)
                    (plans[0], plans[i]) = (plans[i], plans[0]);
            }
        }
        var scenarios = plans.Select(plan => Scenario(candidates, plan.Allocations,
            $"Distribuição calculada com os limites por classe, concentração e sinais do Radar. Valor alocado de R$ {plan.Allocations.Sum(a => a.Amount):N2}.")).ToArray();
        var winner = scenarios[0];
        var runner = scenarios.Skip(1).FirstOrDefault();
        var chosen = candidates.Single(x => x.CandidateKey == winner.Allocations[0].Key);
        var type = winner.Allocations.Count > 1 ? PortfolioDecisionType.SplitContribution
            : chosen.HasPosition ? PortfolioDecisionType.ReinforceExisting : PortfolioDecisionType.AddNewAsset;
        var factor = usedOutlook ? "FutureDeviation" : "ProjectedComposition";
        if (!usedOutlook && runner is not null && winner.Allocations.Count == 1 && runner.Allocations.Count == 1)
        {
            if (QualityRank(candidates, financial, winner) > QualityRank(candidates, financial, runner)) factor = "FinancialQuality";
            else if (plans[0].Cost == plans[1].Cost && CompareRelativeValuation(candidates, financial, winner.Allocations[0], runner.Allocations[0]) < 0)
                factor = "RelativeValuation";
        }
        var severe = WorsensSevereConcentration(candidates, winner.Allocations);
        var evidence = new IntegratedDecisionEvidence(
            needs.Length == 0 ? "Classes dentro da tolerância de rebalanceamento." : $"{ContributionText.AssetClassLabel(needs[0].AssetClass)} abaixo da meta em {needs[0].GapPercentagePoints:0.##} p.p.",
            winner.Improvement, needs.Length == 0 ? CandidateStructuralFit.Neutral
                : severe ? CandidateStructuralFit.AddressesPrimaryNeedButWorsensConcentration : CandidateStructuralFit.DirectlyAddressesPrimaryNeed,
            severe ? "Aumenta concentração severa." : "Não aumenta concentração severa.",
            winner.ExposureImpacts?.Any(x => x.AfterPercentage < x.BeforePercentage) == true ? "Reduz exposição conhecida." : "Sem redução comprovada nas exposições conhecidas.",
            winner.Allocations.Count == 1 ? financial.FirstOrDefault(x => x.AssetId == chosen.Identity.AssetId)?.Quality.Category ?? "InsufficientData" : "Composition",
            factor == "RelativeValuation" ? "RelativeValuation" : "NotUsed",
            candidates.Any(c => c.RecentContributionCount > 0 && winner.Allocations.Any(a => a.Key == c.CandidateKey))
                ? "Aportes recentes considerados." : "Sem aporte recente nos ativos selecionados.", factor, null);
        var reason = $"O motor local avaliou {search.Evaluated} {(search.Evaluated == 1 ? "composição" : "composições")} considerando metas, concentração, aportes recentes e alertas do Radar.";
        var balance = amount - winner.Allocations.Sum(x => x.Amount);
        if (balance > 0) reason += " Parte do aporte ficou sem alocação pelos limites de classe ou pelos preços unitários disponíveis.";
        return new PortfolioDecision(type, amount, needs.FirstOrDefault(), winner, scenarios.Skip(1).ToArray(),
            [reason], MissingData(exposure), secondary, exposure, financial, evidence)
            { StructuralNeeds = structuralNeeds, RebalanceMode = mode, EvaluatedCompositions = search.Evaluated };
    }

    private static int QualityRank(IReadOnlyList<ContributionCandidate> candidates, IReadOnlyList<CandidateFinancialEvaluation> financial, ContributionScenario scenario) => scenario.Allocations
        .Select(a => candidates.Single(x => x.CandidateKey == a.Key)).Select(x => financial.FirstOrDefault(f => f.AssetId == x.Identity.AssetId)?.Quality)
        .Where(x => x is not null && x.Category is "Acceptable" or "Weak" or "WeakEvidence")
        .Select(x => x!.Category == "Acceptable" ? 2 : 1).DefaultIfEmpty(0).Min();

    private static int CompareRelativeValuation(
        IReadOnlyList<ContributionCandidate> candidates,
        IReadOnlyList<CandidateFinancialEvaluation> financial,
        CandidateAllocation left,
        CandidateAllocation right)
    {
        var leftCandidate = candidates.Single(x => x.CandidateKey == left.Key);
        var rightCandidate = candidates.Single(x => x.CandidateKey == right.Key);
        if (leftCandidate.AssetClass != rightCandidate.AssetClass
            || leftCandidate.SectorCategory is null
            || leftCandidate.SectorCategory != rightCandidate.SectorCategory)
            return 0;

        // The historical model uses one reference distribution per multiple. Keep
        // legacy work items comparable only when like-for-like metrics agree.
        if (leftCandidate.CandidateIntelligence?.History is not null || rightCandidate.CandidateIntelligence?.History is not null) return 0;
        var l = financial.FirstOrDefault(x => x.AssetId == leftCandidate.Identity.AssetId)?.Valuation;
        var r = financial.FirstOrDefault(x => x.AssetId == rightCandidate.Identity.AssetId)?.Valuation;
        if (l?.Freshness != FinancialEvidenceFreshness.Fresh || r?.Freshness != FinancialEvidenceFreshness.Fresh) return 0;
        var directions = l.Metrics.Where(x => x.Value > 0 && x.Metric is "P/E" or "P/B" or "EV/EBITDA")
            .Join(r.Metrics.Where(x => x.Value > 0), x => x.Metric, x => x.Metric, (a, b) => a.Value.CompareTo(b.Value))
            .Where(v => v != 0).Distinct().ToArray();
        return directions.Length == 1 ? directions[0] : 0;
    }

    public PortfolioDecision Decide(decimal amount, IReadOnlyList<ContributionCandidate> candidates, IReadOnlyList<(Guid AssetId, decimal Amount)> recommended)
        => Decide(amount, candidates, recommended.Select(x => new CandidateAllocation(CandidateIdentity.Known(x.AssetId), x.Amount)).ToArray());

    public PortfolioDecision Decide(decimal amount, IReadOnlyList<ContributionCandidate> candidates, IReadOnlyList<CandidateAllocation> recommended)
    {
        candidates ??= Array.Empty<ContributionCandidate>();
        var exposure = PortfolioExposureAggregator.Aggregate(candidates);
        var secondary = PortfolioExposureAggregator.DetectNeeds(candidates, exposure);
        var structuralNeeds = PortfolioExposureAggregator.DetectStructuralNeeds(candidates, exposure);
        var missing = MissingData(exposure);
        var financial = candidates.Where(x => x.Identity.AssetId is not null).Select(x => CandidateFinancialEvaluator.Evaluate(x.Identity.AssetId!.Value, x.AssetType, x.FinancialSnapshot, x.AnalysisAt)).ToArray();
        var needs = candidates.GroupBy(x => x.AssetClass).Select(g => { var f = g.First(); return new PortfolioNeed(g.Key, f.CurrentClassWeight, f.TargetClassWeight, f.TargetClassWeight - f.CurrentClassWeight); }).Where(x => x.GapPercentagePoints > 2m).OrderByDescending(x => x.GapPercentagePoints).ThenBy(x => x.AssetClass.ToString(), StringComparer.Ordinal).ToArray();
        if (needs.Length == 0) return NoAction(amount, "Não há uma necessidade de alocação suficientemente relevante agora.", secondary, exposure, missing, financial) with { StructuralNeeds = structuralNeeds };
        var byKey = candidates.ToDictionary(x => x.CandidateKey);
        var allocations = recommended.Where(x => x.Amount > 0 && byKey.ContainsKey(x.Key)).ToArray();
        if (allocations.Length == 0) return NoAction(amount, "O Prumo não encontrou um candidato elegível para a necessidade atual.", secondary, exposure, missing, financial) with { StructuralNeeds = structuralNeeds };
        var scenario = Scenario(candidates, allocations, $"A classe {needs[0].AssetClass} está {needs[0].GapPercentagePoints:0.##} p.p. abaixo do target.");
        if (scenario.Improvement <= 0.01m) return NoAction(amount, "O Prumo não encontrou um aporte suficientemente adequado entre os candidatos conhecidos.", secondary, exposure, missing, financial) with { StructuralNeeds = structuralNeeds };
        var type = allocations.Length > 1 ? PortfolioDecisionType.SplitContribution : byKey[allocations[0].Key].HasPosition ? PortfolioDecisionType.ReinforceExisting : PortfolioDecisionType.AddNewAsset;
        var alternatives = candidates.Where(x => !x.HasBlock && x.AssetClass == needs[0].AssetClass && allocations.All(a => a.Key != x.CandidateKey)).OrderByDescending(x => FinancialRank(financial, x.CandidateKey)).ThenByDescending(x => x.DecisionScore).ThenBy(x => x.RecentContributionCount).ThenBy(x => x.Ticker, StringComparer.Ordinal).ThenBy(x => x.CandidateKey.Value, StringComparer.Ordinal).Take(2).Select(x => Scenario(candidates, new[] { new CandidateAllocation(x.Identity, amount) }, $"{x.Ticker} é uma alternativa conhecida para a classe atualmente mais defasada.")).Where(x => x.Improvement > 0.01m).ToArray();
        var safer = alternatives.FirstOrDefault(x => WorsensSevereConcentration(candidates, allocations) && !WorsensSevereConcentration(candidates, x.Allocations));
        if (safer is not null)
        {
            scenario = safer with { Reasons = scenario.Reasons.Concat(new[] { "A alternativa foi preferida porque não aumenta uma concentração severa de ativo." }).ToArray() };
            type = scenario.Allocations.Count > 1 ? PortfolioDecisionType.SplitContribution : byKey[scenario.Allocations[0].Key].HasPosition ? PortfolioDecisionType.ReinforceExisting : PortfolioDecisionType.AddNewAsset;
        }
        var winner = byKey[scenario.Allocations[0].Key];
        var concentration = WorsensSevereConcentration(candidates, scenario.Allocations) ? "Aumenta concentração severa." : "Não aumenta concentração severa.";
        var secondaryEffect = scenario.ExposureImpacts?.Any(x => x.AfterPercentage < x.BeforePercentage) == true ? "Melhora exposição secundária conhecida." : "Sem melhoria secundária comprovada.";
        var quality = financial.FirstOrDefault(x => x.AssetId == winner.Identity.AssetId)?.Quality.Category ?? "InsufficientData";
        var evidence = new IntegratedDecisionEvidence($"{needs[0].AssetClass} abaixo do target em {needs[0].GapPercentagePoints:0.##} p.p.", scenario.Improvement,
            WorsensSevereConcentration(candidates, scenario.Allocations) ? CandidateStructuralFit.AddressesPrimaryNeedButWorsensConcentration : CandidateStructuralFit.DirectlyAddressesPrimaryNeed,
            concentration, secondaryEffect, quality, "NotUsed",
            winner.RecentContributionCount > 0 ? "Recebeu aporte recentemente; contexto considerado." : "Sem aporte recente relevante.",
            safer is not null ? "LowerResultingConcentration" : "PrimaryNeedImprovement", alternatives.FirstOrDefault() is null ? null : "Alternativa estruturalmente comparável avaliada e não selecionada.");
        return new PortfolioDecision(type, amount, needs[0], scenario, alternatives, new[] { "O cenário recomendado produz a melhor melhora mensurável entre os candidatos avaliados." }, missing, secondary, exposure, financial, evidence) with { StructuralNeeds = structuralNeeds };
    }

    private static ContributionScenario Scenario(IReadOnlyList<ContributionCandidate> candidates, IReadOnlyList<CandidateAllocation> allocations, string reason)
    {
        var before = ContributionProjectionEvaluator.AggregateClassDeviation(candidates, Array.Empty<CandidateAllocation>());
        var after = ContributionProjectionEvaluator.AggregateClassDeviation(candidates, allocations);
        var beforeExposure = PortfolioExposureAggregator.Aggregate(candidates);
        var afterExposure = PortfolioExposureAggregator.Aggregate(candidates, allocations);
        var impacts = PortfolioExposureAggregator.Compare(beforeExposure, afterExposure);
        return new(allocations, before, after, before - after, new[] { reason }.Concat(impacts.Where(x => x.AfterPercentage < x.BeforePercentage).Take(2).Select(x => $"Reduz a concentração conhecida em {x.Dimension} ({x.Key}).")).ToArray(), afterExposure, impacts);
    }

    private static int FinancialRank(IReadOnlyList<CandidateFinancialEvaluation> values, CandidateKey key)
    {
        if (!Guid.TryParse(key.Value.Replace("KnownCatalog:", "", StringComparison.Ordinal), out var id)) return 0;
        var quality = values.FirstOrDefault(x => x.AssetId == id)?.Quality;
        return quality is { Freshness: FinancialEvidenceFreshness.Fresh, Category: "Acceptable" } ? 1 : quality is { Freshness: FinancialEvidenceFreshness.Fresh, Category: "Weak" } ? -1 : 0;
    }

    private static IReadOnlyList<string> MissingData(PortfolioExposureSummary x) => new[] { x.Sector, x.Geography, x.Currency }.Where(x => x.Coverage != ExposureCoverage.Complete).Select(x => $"{x.Dimension}: dados insuficientes.").ToArray();
    private static bool WorsensSevereConcentration(IReadOnlyList<ContributionCandidate> candidates, IReadOnlyList<CandidateAllocation> allocations)
    {
        var total = candidates.Sum(x => x.CurrentValue); var amount = allocations.Sum(x => x.Amount);
        if (total <= 0) return false;
        var before = candidates.Max(x => x.CurrentValue) / total * 100m;
        var additions = allocations.GroupBy(x => x.Key).ToDictionary(x => x.Key, x => x.Sum(y => y.Amount));
        var after = candidates.Max(x => x.CurrentValue + additions.GetValueOrDefault(x.CandidateKey)) / (total + amount) * 100m;
        return after >= 20m && after > before + 0.01m;
    }
    private static PortfolioDecision NoAction(decimal amount, string reason, IReadOnlyList<MultidimensionalPortfolioNeed> secondary, PortfolioExposureSummary exposure, IReadOnlyList<string> missing, IReadOnlyList<CandidateFinancialEvaluation> financial) => new(PortfolioDecisionType.NoAction, amount, null, null, Array.Empty<ContributionScenario>(), new[] { reason }, missing, secondary, exposure, financial);
}
