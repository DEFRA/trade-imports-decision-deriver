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

    // The MRN's declared quantity is allocated across the CHED lines it matches, never reserved in full
    // against each one: a declaration item whose commodity code matches several CHED lines would otherwise
    // be reserved once per line and over-claim the CHED. Each CHED line takes up to its own quantity, in
    // line order; whatever is left of a declaration item goes against the last line it matches, so an
    // over-declaration still reaches Quantity Management and is rejected there.
    private static ReservationCommodityItem[] BuildReservationItems(DecisionEngineContext context)
    {
        var consignmentItems = context.Ched?.SpecifiedConsignment?.IncludedConsignmentItem ?? [];
        var mrnCommodities = context.ClearanceRequest.CustomsDeclaration.ClearanceRequest?.Commodities ?? [];
        var chedDocumentIdentifier = context.ImportDocument?.DocumentReference?.Value;

        var lines = consignmentItems
            .SelectMany(item => item.IncludedTradeLineItem ?? [])
            .Select(tradeLineItem => BuildLine(tradeLineItem, mrnCommodities, chedDocumentIdentifier))
            .Where(line => line != null)
            .Select(line => line!)
            .ToList();

        var lastLineIndexByCommodity = new Dictionary<Commodity, int>(ReferenceEqualityComparer.Instance);
        for (var index = 0; index < lines.Count; index++)
        {
            foreach (var match in lines[index].Matches)
            {
                lastLineIndexByCommodity[match.Commodity] = index;
            }
        }

        var remainingByCommodity = new Dictionary<Commodity, decimal>(ReferenceEqualityComparer.Instance);
        var items = new List<ReservationCommodityItem>();

        for (var index = 0; index < lines.Count; index++)
        {
            var line = lines[index];
            var capacityLeft = line.Capacity;

            foreach (var (commodity, quantity) in line.Matches)
            {
                var remaining = remainingByCommodity.TryGetValue(commodity, out var left) ? left : quantity;

                if (remaining <= 0)
                {
                    continue;
                }

                var allocation =
                    capacityLeft == null || lastLineIndexByCommodity[commodity] == index
                        ? remaining
                        : Math.Min(remaining, Math.Max(capacityLeft.Value, 0));

                if (allocation <= 0)
                {
                    continue;
                }

                items.Add(
                    CreateReservationItem(line.TradeLineItem, commodity, line.ClassCode, allocation, line.UseNetVolume)
                );
                remainingByCommodity[commodity] = remaining - allocation;
                capacityLeft -= allocation;
            }
        }

        return items.ToArray();
    }

    private static ReservationLine? BuildLine(
        TradeLineItem tradeLineItem,
        IEnumerable<Commodity> mrnCommodities,
        string? chedDocumentIdentifier
    )
    {
        var classCode = tradeLineItem
            .ApplicableClassification?.Select(classification => classification.ClassCode?.Value)
            .FirstOrDefault(value => !string.IsNullOrEmpty(value));

        if (classCode == null)
        {
            return null;
        }

        var useNetVolume = UsesNetVolume(tradeLineItem);

        // Every declaration item for this CHED line is considered, not just the first, as several
        // declaration items can share a commodity code against a single CHED trade line
        var matches = mrnCommodities
            .Where(mrn =>
                mrn.TaricCommodityCode?.StartsWith(classCode, StringComparison.OrdinalIgnoreCase) == true
                && mrn.Documents?.Any(document => document.DocumentReference?.Value == chedDocumentIdentifier) == true
            )
            // Net volume is a count (e.g. H87 pieces) so must come from supplementary units, never net mass
            .Select(mrn =>
                (
                    Commodity: mrn,
                    Quantity: useNetVolume ? mrn.SupplementaryUnits : mrn.NetMass ?? mrn.SupplementaryUnits
                )
            )
            .Where(match => match.Quantity != null)
            .Select(match => (match.Commodity, Quantity: match.Quantity!.Value))
            .ToList();

        // Weight is reserved in KGM, so the CHED line's weight is converted to match. A line without a
        // readable quantity places no limit on what is allocated to it.
        var capacity = useNetVolume
            ? TracesCommodityQuantityCheckDecisionRule.ParseDecimal(tradeLineItem.NetVolume?.Content)
            : TracesCommodityQuantityCheckDecisionRule.ConvertWeightToKgm(tradeLineItem.NetWeight);

        return new ReservationLine(tradeLineItem, classCode, useNetVolume, capacity, matches);
    }

    private sealed record ReservationLine(
        TradeLineItem TradeLineItem,
        string ClassCode,
        bool UseNetVolume,
        decimal? Capacity,
        List<(Commodity Commodity, decimal Quantity)> Matches
    );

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
