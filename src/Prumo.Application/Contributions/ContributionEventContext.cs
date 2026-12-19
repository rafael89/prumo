using Prumo.Domain.Enums;

namespace Prumo.Application.Contributions;

public static class ContributionEventContext
{
    public static DateTimeOffset Cutoff(DateTimeOffset asOf) => asOf.AddDays(-120);

    public static IReadOnlyList<ContributionAssessmentContext> AssessmentsForPrompt(CandidateIntelligence intelligence, bool review)
    {
        return intelligence.Assessments
            .Where(x => !Routine(x) && (!review || x.AttentionPriority != "Low" || HasDecisionImpact(x)))
            .OrderByDescending(HasDecisionImpact)
            .ThenByDescending(x => x.AttentionPriority switch { "Critical" => 3, "High" => 2, "Medium" => 1, _ => 0 })
            .ThenByDescending(x => x.EvidenceReferences.FirstOrDefault(e => e.Type == "PortfolioAssessment")?.OccurredAt)
            .DistinctBy(x => (x.Summary, x.ActionRequirement, x.CapitalDecisionImpact, x.WhyItMatters))
            .ToArray();
    }

    private static bool Routine(ContributionAssessmentContext x) =>
        x.AttentionPriority == "Low" && x.ActionRequirement == "None" && x.CapitalDecisionImpact == "None";

    public static IReadOnlyList<CandidateIntelligenceEvent> SelectForPrompt(CandidateIntelligence intelligence, DateTimeOffset asOf, bool review = false)
    {
        var cutoff = Cutoff(asOf);
        var decisionEvents = intelligence.Assessments.Where(HasDecisionImpact)
            .Select(x => x.InvestmentEventId).ToHashSet();

        var routine = intelligence.Assessments.Where(Routine).Select(x => x.InvestmentEventId).ToHashSet();
        var covered = AssessmentsForPrompt(intelligence, review).Select(x => x.InvestmentEventId).ToHashSet();
        return intelligence.RecentEvents
            .Select(evt => new { Event = evt, Date = evt.PublishedAt ?? evt.OccurredAt, IsDecisionEvent = decisionEvents.Contains(evt.EventId) })
            .Where(x => !(x.Date > asOf) && (x.IsDecisionEvent || x.Date >= cutoff))
            .Where(x => x.IsDecisionEvent || x.Event.Type == InvestmentEventType.Liquidation ||
                (!covered.Contains(x.Event.EventId) && (!routine.Contains(x.Event.EventId) || EventPriority(x.Event.Type) > 0)
                    && (!review || EventPriority(x.Event.Type) > 0)))
            .OrderByDescending(x => x.IsDecisionEvent)
            .ThenByDescending(x => EventPriority(x.Event.Type))
            .ThenByDescending(x => x.Date)
            .ThenBy(x => x.Event.EventId)
            .DistinctBy(x => (x.Event.Type, x.Event.Summary, x.Date))
            .Where((x, index) => x.IsDecisionEvent || x.Event.Type == InvestmentEventType.Liquidation || index < (review ? 1 : 3))
            .Select(x => x.Event)
            .ToArray();
    }

    private static bool HasDecisionImpact(ContributionAssessmentContext assessment)
        => assessment.CapitalDecisionImpact is nameof(CapitalDecisionImpact.Block) or nameof(CapitalDecisionImpact.Caution) or nameof(CapitalDecisionImpact.Favor)
            || assessment.ActionRequirement is nameof(ActionRequirement.Review) or nameof(ActionRequirement.Act);

    private static int EventPriority(InvestmentEventType type) => type switch
    {
        InvestmentEventType.Liquidation => 2,
        InvestmentEventType.FinancialResult or InvestmentEventType.CapitalRaise or InvestmentEventType.CorporateAction or InvestmentEventType.AssetTransaction => 1,
        InvestmentEventType.Distribution => -1,
        _ => 0
    };
}
