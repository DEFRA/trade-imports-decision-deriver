using Defra.TradeImportsDecisionDeriver.Deriver.Matching;
using Trade.Gateway.Api.Contract.Certificate;

namespace Defra.TradeImportsDecisionDeriver.Deriver.Decisions;

public class DecisionContext(
    List<DecisionImportPreNotification> notifications,
    List<CustomsDeclarationWrapper> customsDeclarations,
    List<DefraUNVTDCHEDProfile> cheds
)
{
    public List<DecisionImportPreNotification> Notifications { get; } = notifications;
    public List<CustomsDeclarationWrapper> CustomsDeclarations { get; } = customsDeclarations;
    public List<DefraUNVTDCHEDProfile> Cheds { get; } = cheds;

    /// <summary>
    /// Outcome of each CHED reservation made during this decision run, keyed by CHED identifier and MRN.
    /// The decision engine runs once per check/document/CHED combination, but a reservation covers the
    /// whole CHED against the MRN, so it must only be placed once per run and the outcome shared.
    /// </summary>
    public Dictionary<(string ChedId, string Mrn), ReservationOutcome> ReservationOutcomes { get; } = new();
}

public sealed record ReservationOutcome(bool Succeeded, DecisionInternalFurtherDetail FurtherDetail);
