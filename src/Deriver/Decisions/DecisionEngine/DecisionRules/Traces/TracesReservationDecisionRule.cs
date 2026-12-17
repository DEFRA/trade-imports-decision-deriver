using System.Text.Json;
using Defra.TradeImportsDataApi.Domain.CustomsDeclaration;
using Defra.TradeImportsDecisionDeriver.Deriver.Configuration;
using Defra.TradeImportsDecisionDeriver.Deriver.Extensions;
using Microsoft.Extensions.Options;
using Refit;
using Trade.Gateway.Api.Contract.Certificate;
using Trade.Gateway.Api.Contract.Customs;
using TradeImportsQuantityMgmt.Client.Clients;
using TradeImportsQuantityMgmt.Contract;
using ChedReservationRequest = TradeImportsQuantityMgmt.Contract.ChedReservationRequest;
using ReservationCommodityItem = TradeImportsQuantityMgmt.Contract.ReservationCommodityItem;

namespace Defra.TradeImportsDecisionDeriver.Deriver.Decisions.DecisionEngine.DecisionRules.Traces;

public sealed class TracesReservationDecisionRule(
    IQuantityManagementClient quantityManagementClient,
    IOptions<DecisionRulesOptions> options
) : IDecisionRule
{
    public DecisionEngineResult Execute(DecisionEngineContext context, DecisionRuleDelegate next)
    {
        var result = next(context);

        if (!result.Code.IsRelease() || context.Level3Succeeded != true || context.CheckCode.IsIuu())
        {
            context.Logger.LogInformation(
                "Skipping reservation for {Ched} : {Mrn}",
                context.Ched?.ExchangedDocument.Identifier,
                context.ClearanceRequest.MovementReferenceNumber
            );
            return result;
        }

        var outcome = GetOrReserve(context);

        if (outcome.Succeeded)
            return new DecisionEngineResult(DecisionCode.C03, nameof(TracesReservationDecisionRule));

        var internalCode = outcome.FurtherDetail;

        switch (options.Value.Traces.Level4Mode)
        {
            case RuleMode.Live:
                return new DecisionEngineResult(
                    DecisionCode.X00,
                    nameof(TracesReservationDecisionRule),
                    internalCode,
                    DecisionResultMode.Active,
                    DecisionRuleLevel.Level4
                );
            default:
                result.AddResult(
                    new DecisionEngineResult(
                        DecisionCode.X00,
                        nameof(TracesReservationDecisionRule),
                        internalCode,
                        DecisionResultMode.Passive,
                        DecisionRuleLevel.Level4
                    )
                );
                return result;
        }
    }

    // The engine runs once per check/document/CHED combination for a commodity, but a reservation covers the
    // whole CHED against the MRN. Reserve once per decision run and share the outcome, otherwise Quantity
    // Management records a separate reservation for every combination.
    private ReservationOutcome GetOrReserve(DecisionEngineContext context)
    {
        var chedId = context.Ched?.ExchangedDocument.Identifier!;
        var mrn = context.ClearanceRequest.MovementReferenceNumber;
        var key = (chedId, mrn);

        if (context.DecisionContext.ReservationOutcomes.TryGetValue(key, out var existing))
        {
            context.Logger.LogInformation(
                "Reusing reservation outcome for {Ched} : {Mrn} from earlier in this decision run",
                chedId,
                mrn
            );
            return existing;
        }

        context.Logger.LogInformation("Running reservation for {Ched} : {Mrn}", chedId, mrn);

        var request = new ChedReservationRequest { Items = BuildReservationItems(context) };

        // usage of .GetAwaiter().GetResult(); is temp until we can refactor the decision engine to be async
        var response = quantityManagementClient
            .PutChedReservation(chedId, mrn, request, CancellationToken.None)
            .GetAwaiter()
            .GetResult();

        var outcome = response.IsSuccessful
            ? new ReservationOutcome(true, default)
            : new ReservationOutcome(false, MapFailure(response.Error));

        context.DecisionContext.ReservationOutcomes[key] = outcome;
        return outcome;
    }

    private static DecisionInternalFurtherDetail MapFailure(Exception? error)
    {
        if (error is not ApiException apiEx)
            return DecisionInternalFurtherDetail.E40;

        // Deserialize with default (case-sensitive) options rather than apiEx.GetContentAsAsync: Refit's
        // default options are case-insensitive, so "reason" binds to the read-only Reason property and is
        // dropped instead of landing in Extensions, which is where Reason reads it from.
        var problem = TryReadProblemDetails(apiEx.Content);

        return problem?.Reason switch
        {
            ReservationFailureReason.CnCodesMismatch => DecisionInternalFurtherDetail.E41,
            ReservationFailureReason.InappropriateStatus => DecisionInternalFurtherDetail.E42,
            ReservationFailureReason.QuantitiesInsufficient => DecisionInternalFurtherDetail.E43,
            ReservationFailureReason.WriteOffExists => DecisionInternalFurtherDetail.E44,
            ReservationFailureReason.LineNumbersMismatch => DecisionInternalFurtherDetail.E45,
            ReservationFailureReason.MeasurementUnitMismatch => DecisionInternalFurtherDetail.E46,
            ReservationFailureReason.QuantitiesCannotBeValidated => DecisionInternalFurtherDetail.E47,
            _ => DecisionInternalFurtherDetail.E40,
        };
    }

    private static ChedReservationProblemDetails? TryReadProblemDetails(string? content)
    {
        if (string.IsNullOrEmpty(content))
            return null;

        try
        {
            return JsonSerializer.Deserialize<ChedReservationProblemDetails>(content);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ReservationCommodityItem[] BuildReservationItems(DecisionEngineContext context)
    {
        var consignmentItems = context.Ched?.SpecifiedConsignment?.IncludedConsignmentItem ?? [];
        var mrnCommodities = context.ClearanceRequest.CustomsDeclaration.ClearanceRequest?.Commodities ?? [];
        var chedDocumentIdentifier = context.ImportDocument?.DocumentReference?.Value;

        var items = new List<ReservationCommodityItem>();

        foreach (var tradeLineItem in consignmentItems.SelectMany(item => item.IncludedTradeLineItem ?? []))
        {
            var classCode = tradeLineItem
                .ApplicableClassification?.Select(classification => classification.ClassCode?.Value)
                .FirstOrDefault(value => !string.IsNullOrEmpty(value));

            if (classCode == null)
            {
                continue;
            }

            // Every declaration item for this CHED line is reserved, not just the first, as several
            // declaration items can share a commodity code against a single CHED trade line
            var matchedCommodities = mrnCommodities.Where(mrn =>
                mrn.TaricCommodityCode?.StartsWith(classCode, StringComparison.OrdinalIgnoreCase) == true
                && mrn.Documents?.Any(document => document.DocumentReference?.Value == chedDocumentIdentifier) == true
            );

            var useNetVolume = UsesNetVolume(tradeLineItem);

            foreach (var matchedCommodity in matchedCommodities)
            {
                // Net volume is a count (e.g. H87 pieces) so must come from supplementary units, never net mass
                var quantity = useNetVolume
                    ? matchedCommodity.SupplementaryUnits
                    : matchedCommodity.NetMass ?? matchedCommodity.SupplementaryUnits;

                if (quantity == null)
                {
                    continue;
                }

                items.Add(CreateReservationItem(tradeLineItem, matchedCommodity, classCode, quantity, useNetVolume));
            }
        }

        return items.ToArray();
    }

    private static ReservationCommodityItem CreateReservationItem(
        TradeLineItem tradeLineItem,
        Commodity matchedCommodity,
        string classCode,
        decimal? quantity,
        bool useNetVolume
    )
    {
        return new ReservationCommodityItem
        {
            GoodsItemNumber = matchedCommodity.ItemNumber,
            CertificateLineNumber = tradeLineItem.SequenceNumeric,
            ClassCode = classCode,
            NetWeightQuantity = useNetVolume ? null : quantity,
            NetWeightUnitOfMeasure = useNetVolume ? null : UniversalUnitOfMeasureType.KGM,
            NetVolumeQuantity = useNetVolume ? quantity : null,
            NetVolumeUnitOfMeasure = useNetVolume ? ParseUnitOfMeasure(tradeLineItem.NetVolume?.UnitCode) : null,
        };
    }

    private static bool UsesNetVolume(TradeLineItem tradeLineItem) =>
        tradeLineItem.NetWeight == null && tradeLineItem.NetVolume != null;

    private static UniversalUnitOfMeasureType ParseUnitOfMeasure(string? unitCode) =>
        Enum.TryParse<UniversalUnitOfMeasureType>(unitCode, ignoreCase: true, out var unitOfMeasure)
            ? unitOfMeasure
            : UniversalUnitOfMeasureType.KGM;
}
