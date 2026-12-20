using Prumo.Domain.Enums;

namespace Prumo.Application.Contributions;

public enum UnderlyingSectorExposureStatus { Available, Unavailable }

public sealed record UnderlyingSectorExposure(
    UnderlyingSectorExposureStatus Status,
    IReadOnlyDictionary<string, decimal>? Sectors = null)
{
    public static UnderlyingSectorExposure Unavailable { get; } = new(UnderlyingSectorExposureStatus.Unavailable);
}

public static class SectorExposureSemantics
{
    // InferFundType also supplies a default for the local engine. Never present that default as evidence.
    public static FundType? InferredFundTypeForPrompt(AssetType assetType, string? sector)
    {
        if (assetType != AssetType.Fii || string.IsNullOrWhiteSpace(sector)) return null;
        var type = InferFundType(assetType, sector);
        if (type != FundType.Brick) return type;
        return sector.Trim().ToLowerInvariant() is "logistics real estate" or "industrial real estate"
            or "shopping centers" or "urban retail real estate" or "brick" ? FundType.Brick : null;
    }

    public static FundType InferFundType(AssetType assetType, string? sector) =>
        assetType == AssetType.Fii && string.Equals(sector?.Trim(), "Fund of Funds", StringComparison.OrdinalIgnoreCase)
            ? FundType.FundOfFunds
            : assetType == AssetType.Fii && sector?.Contains("Receivables", StringComparison.OrdinalIgnoreCase) == true
                ? FundType.Receivables
                : assetType == AssetType.Fii ? FundType.Brick : FundType.Unknown;

    public static bool IsFundOfFunds(FundType fundType, string? sector) =>
        fundType == FundType.FundOfFunds || string.Equals(sector?.Trim(), "Fund of Funds", StringComparison.OrdinalIgnoreCase);
}
