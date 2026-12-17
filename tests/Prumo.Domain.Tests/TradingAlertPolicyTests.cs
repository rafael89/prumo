using Prumo.Application.Radar;
using Prumo.Domain.Entities;
using Prumo.Domain.Enums;

namespace Prumo.Domain.Tests;

public sealed class TradingAlertPolicyTests
{
    private static readonly DateTimeOffset Publication = DateTimeOffset.Parse("2026-12-16T18:00:00Z");
    private const string Warning = "Esse processo pode provocar oscilações atípicas no preço e no volume de negociação das cotas.";

    [Fact]
    public void Trxf11_uses_the_next_rebalance_and_not_the_previous_one_or_the_signature()
    {
        var text = "No fechamento do mercado do dia 18 de dezembro de 2026, haverá o rebalanceamento da carteira do\n" +
            "índice internacional FTSE Russell, da qual o Fundo faz parte. Esse processo é realizado periodicamente, " +
            "seguindo a metodologia do índice, e pode provocar oscilações atípicas no preço e no volume de negociação " +
            "das cotas do Fundo, tendo ocorrido pela última vez no fechamento do mercado do dia 18 de setembro de 2026. " +
            "São Paulo, 16 de dezembro de 2026.";
        var alert = TradingAlertPolicy.Detect(text, Publication);
        Assert.NotNull(alert);
        Assert.Equal(new DateOnly(2026, 12, 18), alert.TradingAlertThrough);
        Assert.True(RadarEventPolicy.IsLiteral(text, alert.Evidence));
        Assert.True(RadarEventPolicy.IsLiteral(text, alert.ConsequenceEvidence));
        Assert.False(TradingAlertPolicy.IsExpired(alert, DateTimeOffset.Parse("2026-12-19T02:59:59Z")));
        Assert.True(TradingAlertPolicy.IsExpired(alert, DateTimeOffset.Parse("2026-12-19T03:00:00Z")));
        Assert.False(TradingAlertPolicy.IsExpired(new RadarEventDetails(Deadline: "18/12/2026"), Publication.AddDays(10)));
    }

    [Theory]
    [InlineData("Em 18/12/2026 haverá o rebalanceamento da carteira do índice FTSE.")]
    [InlineData("Em 18/12/2026 haverá o rebalanceamento da carteira do fundo. " + Warning)]
    [InlineData("Em 18/09/2026 haverá o rebalanceamento do índice. " + Warning)]
    [InlineData("Em 31/02/2027 haverá o rebalanceamento do índice. " + Warning)]
    [InlineData("O rebalanceamento do índice ocorreu em 18/12/2026. " + Warning)]
    [InlineData("Haverá o rebalanceamento do índice. " + Warning + " São Paulo, 18/12/2026.")]
    [InlineData("Em 18/12/2026 haverá o rebalanceamento do índice. Isso não pode provocar oscilações atípicas no preço.")]
    [InlineData("O rebalanceamento do índice não ocorrerá em 18/12/2026. " + Warning)]
    [InlineData("Haverá o rebalanceamento do índice em 18/12/2026 ou 20/12/2026. " + Warning)]
    [InlineData("Em 18/12/2026 haverá o rebalanceamento do índice. " + Warning + " O evento foi cancelado.")]
    public void Ambiguous_past_or_routine_notices_do_not_generate_an_alert(string text)
        => Assert.Null(TradingAlertPolicy.Detect(text, Publication));

    [Fact]
    public void Model_cannot_assign_an_expiry_date_to_an_unrelated_event()
    {
        var input = new RadarEventDetails(TradingAlertThrough: new DateOnly(2026, 12, 18));
        Assert.Null(RadarEventPolicy.Validate(input, "Aviso", AnalysisImportance.Relevant).TradingAlertThrough);
    }
}
