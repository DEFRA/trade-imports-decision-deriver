using System.Text.RegularExpressions;
using Defra.TradeImportsDataApi.Domain.CustomsDeclaration;

namespace Defra.TradeImportsDecisionDeriver.Deriver.Decisions;

public static partial class FisNotificationReference
{
    // e.g. GBN-FIS-26-PG0JKM: two-digit year, then six characters from an alphabet without I, L, O or U
    [GeneratedRegex("^GBN-FIS-[0-9]{2}-[0-9A-HJKMNP-TV-Z]{6}$")]
    private static partial Regex Pattern();

    public static bool IsMatch(string? reference) => reference is not null && Pattern().IsMatch(reference);

    public static bool HasFisNotificationReference(this ImportDocument document) =>
        document.HasValidIuuDocumentReference() && IsMatch(document.DocumentReference?.Value);
}
