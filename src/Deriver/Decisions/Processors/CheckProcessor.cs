using Defra.TradeImportsDataApi.Domain.CustomsDeclaration;
using Defra.TradeImportsDecisionDeriver.Deriver.Configuration;
using Defra.TradeImportsDecisionDeriver.Deriver.Decisions.DecisionEngine;
using Defra.TradeImportsDecisionDeriver.Deriver.Matching;
using Microsoft.Extensions.Options;
using Trade.Gateway.Api.Contract.Certificate;

namespace Defra.TradeImportsDecisionDeriver.Deriver.Decisions.Processors;

public interface ICheckProcessor
{
    IEnumerable<CheckDecisionResult> Process(
        DecisionContext context,
        CustomsDeclarationWrapper clearanceRequest,
        Commodity commodity,
        CommodityCheck check
    );
}

public class CheckProcessor(
    IDecisionRulesEngineFactory decisionRulesEngineFactory,
    IOptions<DecisionRulesOptions> decisionRulesOptions
) : ICheckProcessor
{
    private static readonly ImportDocument[] s_emptyDocuments = Array.Empty<ImportDocument>();

    public IEnumerable<CheckDecisionResult> Process(
        DecisionContext context,
        CustomsDeclarationWrapper clearanceRequest,
        Commodity commodity,
        CommodityCheck check
    )
    {
        var documents = commodity.Documents ?? s_emptyDocuments;
        var checkCodeValue = check.CheckCode!;
        var checkCode = new CheckCode { Value = checkCodeValue };

        if (checkCode.IsIuu())
        {
            return ProcessIuu(context, clearanceRequest, commodity, checkCode, documents);
        }

        var output = new List<CheckDecisionResult>(documents.Length);
        var foundValidDocument = false;

        for (var i = 0; i < documents.Length; i++)
        {
            var document = documents[i];

            if (!checkCode.IsValidDocumentCode(document.DocumentCode) || !document.HasValidDocumentReference())
            {
                continue;
            }

            foundValidDocument = true;

            var documentCode = document.DocumentCode!;
            var documentIdentifier = document.GetDocumentReferenceIdentifier();

            var cheds = FindTrachesCheds(context.Cheds, document.DocumentReference?.Value!);

            var notifications = FindDecisionImportPreNotification(
                context.Notifications,
                documentCode,
                documentIdentifier!
            );

            var decisionImportPreNotifications =
                notifications as DecisionImportPreNotification[] ?? notifications.ToArray();
            if (decisionImportPreNotifications.Any() || cheds.Any())
            {
                output.AddRange(
                    ProcessNotification(context, clearanceRequest, commodity, notifications, checkCode, document, cheds)
                );
            }
            else
            {
                var resolverContext = new DecisionEngineContext(
                    context,
                    decisionRulesOptions.Value,
                    null!,
                    clearanceRequest,
                    commodity,
                    checkCode,
                    document,
                    null
                );

                var result = RunEngine(Constants.ChedSource.Unknown, checkCode, resolverContext);
                output.Add(
                    new CheckDecisionResult(
                        null,
                        null!,
                        clearanceRequest.MovementReferenceNumber,
                        commodity.ItemNumber!.Value,
                        document.DocumentReference?.Value,
                        documentCode,
                        checkCodeValue,
                        result.Code,
                        result.RuleName,
                        result.Mode,
                        result.Level,
                        result.FurtherDetail
                    )
                );
            }
        }

        if (!foundValidDocument)
        {
            var resolverContext = new DecisionEngineContext(
                context,
                decisionRulesOptions.Value,
                null!,
                clearanceRequest,
                commodity,
                checkCode,
                null,
                null
            );

            var result = RunEngine(Constants.ChedSource.Unknown, checkCode, resolverContext);
            output.Add(
                new CheckDecisionResult(
                    null,
                    null!,
                    clearanceRequest.MovementReferenceNumber,
                    commodity.ItemNumber!.Value,
                    string.Empty,
                    null,
                    checkCodeValue,
                    result.Code,
                    result.RuleName,
                    result.Mode,
                    result.Level,
                    result.FurtherDetail
                )
            );
        }

        return output.Distinct().ToList();
    }

    /// <summary>
    /// H224 is decided from the item's documents rather than from the source system of a CHED-P:
    /// 1. an IPAFFS CHED-P is matched: existing IPAFFS behaviour, any FIS notification is ignored;
    /// 2. a CHED-P is referenced but not yet received: wait for it (it may be an IPAFFS CHED-P);
    /// 3. a FIS notification is referenced: decide from the FIS notification, no CHED-P required;
    /// 4. a TRACES CHED-P is matched but no FIS notification is referenced: no IUU certificate (E76);
    /// 5. nothing is referenced: orphan check code.
    /// </summary>
    private List<CheckDecisionResult> ProcessIuu(
        DecisionContext context,
        CustomsDeclarationWrapper clearanceRequest,
        Commodity commodity,
        CheckCode checkCode,
        ImportDocument[] documents
    )
    {
        var output = new List<CheckDecisionResult>();

        var chedDocuments = documents
            .Where(document =>
                checkCode.IsValidDocumentCode(document.DocumentCode) && document.HasValidDocumentReference()
            )
            .Select(document =>
                (
                    Document: document,
                    Notifications: FindDecisionImportPreNotification(
                            context.Notifications,
                            document.DocumentCode!,
                            document.GetDocumentReferenceIdentifier()
                        )
                        .ToArray(),
                    Cheds: FindTrachesCheds(context.Cheds, document.DocumentReference?.Value!).ToArray()
                )
            )
            .ToArray();

        var ipaffsMatched = chedDocuments.Where(x => x.Notifications.Length > 0).ToArray();
        if (ipaffsMatched.Length > 0)
        {
            foreach (var (document, notifications, _) in ipaffsMatched)
            {
                ProcessImportPreNotification(
                    context,
                    clearanceRequest,
                    commodity,
                    notifications,
                    checkCode,
                    document,
                    output
                );
            }

            return output.Distinct().ToList();
        }

        var awaitingChed = chedDocuments.Where(x => x.Cheds.Length == 0).ToArray();
        if (awaitingChed.Length > 0)
        {
            foreach (var (document, _, _) in awaitingChed)
            {
                output.Add(
                    RunIuuEngine(
                        Constants.ChedSource.Unknown,
                        context,
                        clearanceRequest,
                        commodity,
                        checkCode,
                        document,
                        null
                    )
                );
            }

            return output.Distinct().ToList();
        }

        var fisDocuments = documents.Where(document => document.HasFisNotificationReference()).ToArray();
        if (fisDocuments.Length > 0)
        {
            foreach (var document in fisDocuments)
            {
                output.Add(
                    RunIuuEngine(
                        Constants.IuuSource.Fis,
                        context,
                        clearanceRequest,
                        commodity,
                        checkCode,
                        document,
                        null
                    )
                );
            }

            return output.Distinct().ToList();
        }

        if (chedDocuments.Length > 0)
        {
            foreach (var (document, _, cheds) in chedDocuments)
            {
                foreach (var ched in cheds)
                {
                    output.Add(
                        RunIuuEngine(
                            Constants.IuuSource.Fis,
                            context,
                            clearanceRequest,
                            commodity,
                            checkCode,
                            document,
                            ched
                        )
                    );
                }
            }

            return output.Distinct().ToList();
        }

        output.Add(
            RunIuuEngine(Constants.ChedSource.Unknown, context, clearanceRequest, commodity, checkCode, null, null)
        );

        return output;
    }

    private CheckDecisionResult RunIuuEngine(
        string source,
        DecisionContext context,
        CustomsDeclarationWrapper clearanceRequest,
        Commodity commodity,
        CheckCode checkCode,
        ImportDocument? document,
        DefraUNVTDCHEDProfile? ched
    )
    {
        var resolverContext = new DecisionEngineContext(
            context,
            decisionRulesOptions.Value,
            null!,
            clearanceRequest,
            commodity,
            checkCode,
            document,
            ched
        );

        var result = RunEngine(source, checkCode, resolverContext);
        return new CheckDecisionResult(
            null,
            ched,
            clearanceRequest.MovementReferenceNumber,
            commodity.ItemNumber!.Value,
            document is null ? string.Empty : document.DocumentReference?.Value,
            document?.DocumentCode,
            checkCode.Value,
            result.Code,
            result.RuleName,
            result.Mode,
            result.Level,
            result.FurtherDetail
        );
    }

    private List<CheckDecisionResult> ProcessNotification(
        DecisionContext context,
        CustomsDeclarationWrapper clearanceRequest,
        Commodity commodity,
        IEnumerable<DecisionImportPreNotification> notifications,
        CheckCode checkCode,
        ImportDocument document,
        IEnumerable<DefraUNVTDCHEDProfile> cheds
    )
    {
        var output = new List<CheckDecisionResult>();
        if (cheds.Any())
        {
            ProcessCheds(context, clearanceRequest, commodity, checkCode, document, cheds, output);
        }
        else
        {
            ProcessImportPreNotification(
                context,
                clearanceRequest,
                commodity,
                notifications,
                checkCode,
                document,
                output
            );
        }

        return output;
    }

    private void ProcessImportPreNotification(
        DecisionContext context,
        CustomsDeclarationWrapper clearanceRequest,
        Commodity commodity,
        IEnumerable<DecisionImportPreNotification> notifications,
        CheckCode checkCode,
        ImportDocument document,
        List<CheckDecisionResult> output
    )
    {
        foreach (var notification in notifications)
        {
            var resolverContext = new DecisionEngineContext(
                context,
                decisionRulesOptions.Value,
                notification,
                clearanceRequest,
                commodity,
                checkCode,
                document,
                null
            );

            var result = RunEngine(Constants.ChedSource.Ipaffs, checkCode, resolverContext);
            output.Add(
                new CheckDecisionResult(
                    notification,
                    null,
                    clearanceRequest.MovementReferenceNumber,
                    commodity.ItemNumber!.Value,
                    document.DocumentReference?.Value,
                    document.DocumentCode,
                    checkCode.Value,
                    result.Code,
                    result.RuleName,
                    result.Mode,
                    result.Level,
                    result.FurtherDetail
                )
            );

            if (result.PassiveResults != null)
            {
                foreach (var passiveResult in result.PassiveResults)
                {
                    output.Add(
                        new CheckDecisionResult(
                            notification,
                            null,
                            clearanceRequest.MovementReferenceNumber,
                            commodity.ItemNumber!.Value,
                            document.DocumentReference?.Value,
                            document.DocumentCode,
                            checkCode.Value,
                            passiveResult.Code,
                            passiveResult.RuleName,
                            passiveResult.Mode,
                            passiveResult.Level,
                            passiveResult.FurtherDetail
                        )
                    );
                }
            }
        }
    }

    private void ProcessCheds(
        DecisionContext context,
        CustomsDeclarationWrapper clearanceRequest,
        Commodity commodity,
        CheckCode checkCode,
        ImportDocument document,
        IEnumerable<DefraUNVTDCHEDProfile> cheds,
        List<CheckDecisionResult> output
    )
    {
        foreach (var ched in cheds)
        {
            var resolverContext = new DecisionEngineContext(
                context,
                decisionRulesOptions.Value,
                null!,
                clearanceRequest,
                commodity,
                checkCode,
                document,
                ched
            );

            var result = RunEngine(Constants.ChedSource.Traces, checkCode, resolverContext);
            output.Add(
                new CheckDecisionResult(
                    null,
                    ched,
                    clearanceRequest.MovementReferenceNumber,
                    commodity.ItemNumber!.Value,
                    document.DocumentReference?.Value,
                    document.DocumentCode,
                    checkCode.Value,
                    result.Code,
                    result.RuleName,
                    result.Mode,
                    result.Level,
                    result.FurtherDetail
                )
            );

            if (result.PassiveResults != null)
            {
                foreach (var passiveResult in result.PassiveResults)
                {
                    output.Add(
                        new CheckDecisionResult(
                            null,
                            ched,
                            clearanceRequest.MovementReferenceNumber,
                            commodity.ItemNumber!.Value,
                            document.DocumentReference?.Value,
                            document.DocumentCode,
                            checkCode.Value,
                            passiveResult.Code,
                            passiveResult.RuleName,
                            passiveResult.Mode,
                            passiveResult.Level,
                            passiveResult.FurtherDetail
                        )
                    );
                }
            }
        }
    }

    private DecisionEngineResult RunEngine(string source, CheckCode checkCode, DecisionEngineContext context)
    {
        var decisionEngine = decisionRulesEngineFactory.Get(source, checkCode.GetImportNotificationType());
        context.Source = source;
        return decisionEngine.Run(context);
    }

    private static IEnumerable<DecisionImportPreNotification> FindDecisionImportPreNotification(
        List<DecisionImportPreNotification> notifications,
        string documentCode,
        string documentIdentifier
    )
    {
        return from candidate in notifications
            let candidateIdentifier = new ImportDocumentReference(candidate.Id!).GetIdentifier(documentCode)
            where candidateIdentifier == documentIdentifier
            select candidate;
    }

    private static IEnumerable<DefraUNVTDCHEDProfile> FindTrachesCheds(
        List<DefraUNVTDCHEDProfile> cheds,
        string documentIdentifier
    )
    {
        return from candidate in cheds
            where candidate.ExchangedDocument.Identifier == documentIdentifier
            select candidate;
    }
}
