using Defra.TradeImportsDataApi.Api.Client;

namespace Defra.TradeImportsDecisionDeriver.Deriver.Decisions.DecisionEngine.DecisionRules;

/// <summary>
/// Decides an IUU check code (H224) from the FIS notification referenced by the import document,
/// independently of any CHED-P.
/// </summary>
public sealed class FisIuuCheckRule(ITradeImportsDataApiClient apiClient) : IDecisionRule
{
    public DecisionEngineResult Execute(DecisionEngineContext context, DecisionRuleDelegate next)
    {
        if (!context.CheckCode.IsIuu())
        {
            return next(context);
        }

        var document = context.ImportDocument;
        if (document is null || !document.HasFisNotificationReference())
        {
            return new DecisionEngineResult(
                DecisionCode.X00,
                nameof(FisIuuCheckRule),
                DecisionInternalFurtherDetail.E76
            );
        }

        // usage of .GetAwaiter().GetResult(); is temp until we can refactor the decision engine to be async
        var response = apiClient
            .GetIuuNotification(document.DocumentReference!.Value, CancellationToken.None)
            .GetAwaiter()
            .GetResult();

        return response?.IuuNotification != null
            ? MakeDecisionFromIuuOption(response.IuuNotification.IuuOption)
            : new DecisionEngineResult(DecisionCode.X00, nameof(FisIuuCheckRule), DecisionInternalFurtherDetail.E76);
    }

    private static DecisionEngineResult MakeDecisionFromIuuOption(string? iuuOption) =>
        iuuOption switch
        {
            ControlAuthorityIuuOption.IUUOK => new DecisionEngineResult(DecisionCode.C07, nameof(FisIuuCheckRule)),
            ControlAuthorityIuuOption.IUUNotCompliant => new DecisionEngineResult(
                DecisionCode.N07,
                nameof(FisIuuCheckRule)
            ),
            ControlAuthorityIuuOption.IUUNA => new DecisionEngineResult(DecisionCode.C08, nameof(FisIuuCheckRule)),
            _ => new DecisionEngineResult(DecisionCode.H02, nameof(FisIuuCheckRule), DecisionInternalFurtherDetail.E93),
        };
}
