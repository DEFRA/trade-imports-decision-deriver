using Defra.TradeImportsDataApi.Api.Client;
using Defra.TradeImportsDataApi.Domain.CustomsDeclaration;
using Defra.TradeImportsDataApi.Domain.Ipaffs.Constants;
using Defra.TradeImportsDataApi.Domain.Iuu;
using Defra.TradeImportsDecisionDeriver.Deriver.Configuration;
using Defra.TradeImportsDecisionDeriver.Deriver.Decisions;
using Defra.TradeImportsDecisionDeriver.Deriver.Decisions.DecisionEngine;
using Defra.TradeImportsDecisionDeriver.Deriver.Decisions.Processors;
using Defra.TradeImportsDecisionDeriver.Deriver.Matching;
using Defra.TradeImportsDecisionDeriver.TestFixtures;
using Microsoft.Extensions.Options;
using NSubstitute;
using Trade.Gateway.Api.Contract.Certificate;
using ClearanceDecisionBuilder = Defra.TradeImportsDecisionDeriver.Deriver.Decisions.ClearanceDecisionBuilder;

namespace Defra.TradeImportsDecisionDeriver.Deriver.Tests.Decisions;

/// <summary>
/// The four desired outcomes for choosing which notification decides H222 and H224, run end to end
/// through <see cref="DecisionService"/> with the real rules engines. Only the Data API client is stubbed.
/// The IPAFFS CHED says IUUOK (C07); the FIS notification says IUUNotCompliant (N07), so the H224 decision
/// code shows which notification was used.
/// </summary>
public class IuuNotificationScenarioTests
{
    private const string Mrn = "26GB99999999999001";
    private const string IpaffsChedDocumentReference = "GBCHD2025.9200009";
    private const string IpaffsChedId = "CHEDP.GB.2025.9200009";
    private const string TracesChedReference = "CHEDP.IX.2026.12345678";
    private const string FisReference = "GBN-FIS-26-PG0JKM";
    private const string ChedDocumentCode = "N853";
    private const string FisDocumentCode = "C673";

    private readonly ITradeImportsDataApiClient _apiClient = Substitute.For<ITradeImportsDataApiClient>();
    private readonly DecisionService _sut;

    public IuuNotificationScenarioTests()
    {
        _apiClient
            .GetIuuNotification(FisReference, Arg.Any<CancellationToken>())
            .Returns(FisNotification(ControlAuthorityIuuOption.IUUNotCompliant));

        _sut = new DecisionService(
            new ClearanceDecisionBuilder(new TestCorrelationIdGenerator("Test")),
            new CheckProcessor(
                new TestDecisionRulesEngineFactory(_apiClient),
                Options.Create(new DecisionRulesOptions())
            )
        );
    }

    [Fact]
    public void Scenario1_H222AndH224OnIpaffsChed_KeepsExistingBehaviour()
    {
        var results = Process(notifications: [IpaffsChed()], cheds: [], ChedDocument(IpaffsChedDocumentReference));

        var h222 = results.Should().ContainSingle(x => x.CheckCode == "H222").Subject;
        h222.DecisionCode.Should().Be(nameof(DecisionCode.C03));
        h222.DocumentCode.Should().Be(ChedDocumentCode);
        h222.DocumentReference.Should().Be(IpaffsChedDocumentReference);

        var h224 = results.Should().ContainSingle(x => x.CheckCode == "H224").Subject;
        h224.DecisionCode.Should().Be(nameof(DecisionCode.C07));
        h224.DocumentCode.Should().Be(ChedDocumentCode);
        h224.DocumentReference.Should().Be(IpaffsChedDocumentReference);

        _apiClient.DidNotReceiveWithAnyArgs().GetIuuNotification(default!, default);
    }

    [Fact]
    public void Scenario2_H222OnIpaffsChedAndH224OnFis_KeepsExistingBehaviourAndDoesNotUseFis()
    {
        var results = Process(
            notifications: [IpaffsChed()],
            cheds: [],
            ChedDocument(IpaffsChedDocumentReference),
            FisDocument(FisReference)
        );

        var h222 = results.Should().ContainSingle(x => x.CheckCode == "H222").Subject;
        h222.DecisionCode.Should().Be(nameof(DecisionCode.C03));
        h222.DocumentCode.Should().Be(ChedDocumentCode);
        h222.DocumentReference.Should().Be(IpaffsChedDocumentReference);

        var h224 = results.Should().ContainSingle(x => x.CheckCode == "H224").Subject;
        h224.DecisionCode.Should().Be(nameof(DecisionCode.C07));
        h224.DocumentCode.Should().Be(ChedDocumentCode);
        h224.DocumentReference.Should().Be(IpaffsChedDocumentReference);

        _apiClient.DidNotReceiveWithAnyArgs().GetIuuNotification(default!, default);
    }

    [Fact]
    public void Scenario3_H222OnTracesChedAndH224OnFis_DecidesH222FromTracesAndH224FromFis()
    {
        var results = Process(
            notifications: [],
            cheds: [TracesChed()],
            ChedDocument(TracesChedReference),
            FisDocument(FisReference)
        );

        var h222 = results.Should().ContainSingle(x => x.CheckCode == "H222").Subject;
        h222.DecisionCode.Should().Be(nameof(DecisionCode.C03));
        h222.DocumentCode.Should().Be(ChedDocumentCode);
        h222.DocumentReference.Should().Be(TracesChedReference);

        var h224 = results.Should().ContainSingle(x => x.CheckCode == "H224").Subject;
        h224.DecisionCode.Should().Be(nameof(DecisionCode.N07));
        h224.DocumentCode.Should().Be(FisDocumentCode);
        h224.DocumentReference.Should().Be(FisReference);

        _apiClient.Received(1).GetIuuNotification(FisReference, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(ControlAuthorityIuuOption.IUUOK, DecisionCode.C07)]
    [InlineData(ControlAuthorityIuuOption.IUUNotCompliant, DecisionCode.N07)]
    [InlineData(ControlAuthorityIuuOption.IUUNA, DecisionCode.C08)]
    public void Scenario4_H224OnlyOnFis_DecidesFromFis(string iuuOption, DecisionCode expected)
    {
        _apiClient.GetIuuNotification(FisReference, Arg.Any<CancellationToken>()).Returns(FisNotification(iuuOption));

        var results = Process(notifications: [], cheds: [], [FisDocument(FisReference)], [CheckCode.IuuCheckCode]);

        var h224 = results.Should().ContainSingle(x => x.CheckCode == "H224").Subject;
        h224.DecisionCode.Should().Be(expected.ToString());
        h224.DocumentCode.Should().Be(FisDocumentCode);
        h224.DocumentReference.Should().Be(FisReference);
    }

    private ClearanceDecisionResult[] Process(
        List<DecisionImportPreNotification> notifications,
        List<DefraUNVTDCHEDProfile> cheds,
        params ImportDocument[] documents
    ) => Process(notifications, cheds, documents, ["H222", CheckCode.IuuCheckCode]);

    private ClearanceDecisionResult[] Process(
        List<DecisionImportPreNotification> notifications,
        List<DefraUNVTDCHEDProfile> cheds,
        ImportDocument[] documents,
        string[] checkCodes
    )
    {
        var clearanceRequest = new ClearanceRequest
        {
            Commodities =
            [
                new Commodity
                {
                    ItemNumber = 1,
                    TaricCommodityCode = "0302110000",
                    NetMass = 100,
                    Documents = documents,
                    Checks = checkCodes
                        .Select(x => new CommodityCheck { CheckCode = x, DepartmentCode = "PHA" })
                        .ToArray(),
                },
            ],
        };

        var decisions = _sut.Process(
            new DecisionContext(
                notifications,
                [new CustomsDeclarationWrapper(Mrn, new CustomsDeclaration { ClearanceRequest = clearanceRequest })],
                cheds
            )
        );

        decisions.Should().ContainSingle();

        return decisions[0].Decision.Results!.Where(x => x.Mode == nameof(DecisionResultMode.Active)).ToArray();
    }

    private static ImportDocument ChedDocument(string reference) =>
        new()
        {
            DocumentCode = ChedDocumentCode,
            DocumentReference = new ImportDocumentReference(reference),
            DocumentStatus = "JE",
            DocumentControl = "P",
        };

    private static ImportDocument FisDocument(string reference) =>
        new()
        {
            DocumentCode = FisDocumentCode,
            DocumentReference = new ImportDocumentReference(reference),
            DocumentStatus = "JE",
            DocumentControl = "P",
        };

    private static DecisionImportPreNotification IpaffsChed() =>
        new()
        {
            Id = IpaffsChedId,
            Status = ImportNotificationStatus.Validated,
            ImportNotificationType = ImportNotificationType.Cvedp,
            UpdatedSource = DateTime.UtcNow,
            ConsignmentDecision = ConsignmentDecision.AcceptableForInternalMarket,
            IuuCheckRequired = true,
            IuuOption = ControlAuthorityIuuOption.IUUOK,
        };

    private static DefraUNVTDCHEDProfile TracesChed() =>
        new()
        {
            SpecifiedConsignment = new Consignment(),
            ExchangedDocument = new ExchangedDocument
            {
                Identifier = TracesChedReference,
                DocumentStatusCode = TracesNotificationStatus.Validated,
            },
        };

    private static IuuNotificationResponse FisNotification(string iuuOption) =>
        new(
            new IuuNotification
            {
                Reference = FisReference,
                IuuOption = iuuOption,
                LastUpdated = DateTime.UtcNow,
            },
            DateTime.UtcNow,
            DateTime.UtcNow,
            "etag"
        );
}
