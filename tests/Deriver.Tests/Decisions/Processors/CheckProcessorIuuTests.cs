using Defra.TradeImportsDataApi.Domain.CustomsDeclaration;
using Defra.TradeImportsDecisionDeriver.Deriver.Configuration;
using Defra.TradeImportsDecisionDeriver.Deriver.Decisions;
using Defra.TradeImportsDecisionDeriver.Deriver.Decisions.DecisionEngine;
using Defra.TradeImportsDecisionDeriver.Deriver.Decisions.Processors;
using Defra.TradeImportsDecisionDeriver.Deriver.Matching;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Trade.Gateway.Api.Contract.Certificate;

namespace Defra.TradeImportsDecisionDeriver.Deriver.Tests.Decisions.Processors;

/// <summary>
/// Which notification H224 is decided against, for each combination of documents on the item.
/// The engines are stubbed so each result records the source it was routed to.
/// </summary>
public class CheckProcessorIuuTests
{
    private const string IpaffsChedReference = "CHEDP.GB.2025.1234567";
    private const string TracesChedReference = "CHEDP.IX.2026.12345678";
    private const string FisReference = "GBN-FIS-26-PG0JKM";

    private static readonly CommodityCheck s_h224 = new() { CheckCode = CheckCode.IuuCheckCode };

    private readonly CheckProcessor _sut = new(
        new SourceRecordingEngineFactory(),
        Options.Create(new DecisionRulesOptions())
    );

    [Fact]
    public void WhenIpaffsChedMatched_UsesIpaffs()
    {
        var results = Process(
            Commodity(ChedDocument(IpaffsChedReference)),
            notifications: [IpaffsNotification()],
            cheds: []
        );

        results.Should().ContainSingle();
        results[0].RuleName.Should().Be(Constants.ChedSource.Ipaffs);
        results[0].PreNotification!.Id.Should().Be(IpaffsChedReference);
    }

    [Fact]
    public void WhenIpaffsChedMatchedAndFisReferenced_UsesIpaffsAndIgnoresFis()
    {
        var results = Process(
            Commodity(ChedDocument(IpaffsChedReference), FisDocument(FisReference)),
            notifications: [IpaffsNotification()],
            cheds: []
        );

        results.Should().ContainSingle();
        results[0].RuleName.Should().Be(Constants.ChedSource.Ipaffs);
        results[0].DocumentReference.Should().Be(IpaffsChedReference);
    }

    [Fact]
    public void WhenChedReferencedButNotReceivedAndFisReferenced_WaitsForChed()
    {
        var results = Process(
            Commodity(ChedDocument(IpaffsChedReference), FisDocument(FisReference)),
            notifications: [],
            cheds: []
        );

        results.Should().ContainSingle();
        results[0].RuleName.Should().Be("UNKNOWN");
        results[0].DocumentReference.Should().Be(IpaffsChedReference);
    }

    [Fact]
    public void WhenTracesChedMatchedAndFisReferenced_UsesFis()
    {
        var results = Process(
            Commodity(ChedDocument(TracesChedReference), FisDocument(FisReference)),
            notifications: [],
            cheds: [TracesChed()]
        );

        results.Should().ContainSingle();
        results[0].RuleName.Should().Be(Constants.IuuSource.Fis);
        results[0].DocumentCode.Should().Be("C673");
        results[0].DocumentReference.Should().Be(FisReference);
        results[0].Ched.Should().BeNull();
    }

    [Fact]
    public void WhenOnlyFisReferenced_UsesFis()
    {
        var results = Process(Commodity(FisDocument(FisReference)), notifications: [], cheds: []);

        results.Should().ContainSingle();
        results[0].RuleName.Should().Be(Constants.IuuSource.Fis);
        results[0].DocumentReference.Should().Be(FisReference);
    }

    [Fact]
    public void WhenMultipleFisReferenced_DecidesEachFisNotification()
    {
        var results = Process(
            Commodity(FisDocument(FisReference), FisDocument("GBN-FIS-26-ABC123")),
            notifications: [],
            cheds: []
        );

        results.Select(x => x.DocumentReference).Should().BeEquivalentTo(FisReference, "GBN-FIS-26-ABC123");
        results.Should().OnlyContain(x => x.RuleName == Constants.IuuSource.Fis);
    }

    [Fact]
    public void WhenTracesChedMatchedAndNoFisReferenced_UsesFisEngineAgainstChed()
    {
        var results = Process(Commodity(ChedDocument(TracesChedReference)), notifications: [], cheds: [TracesChed()]);

        results.Should().ContainSingle();
        results[0].RuleName.Should().Be(Constants.IuuSource.Fis);
        results[0].DocumentReference.Should().Be(TracesChedReference);
        results[0].Ched.Should().NotBeNull();
    }

    [Fact]
    public void WhenIuuDocumentIsNotAFisReference_TreatedAsOrphan()
    {
        var results = Process(Commodity(FisDocument("GBIUU12345")), notifications: [], cheds: []);

        results.Should().ContainSingle();
        results[0].RuleName.Should().Be("UNKNOWN");
        results[0].DocumentReference.Should().BeEmpty();
    }

    [Fact]
    public void WhenNothingReferenced_TreatedAsOrphan()
    {
        var results = Process(Commodity(), notifications: [], cheds: []);

        results.Should().ContainSingle();
        results[0].RuleName.Should().Be("UNKNOWN");
        results[0].DocumentReference.Should().BeEmpty();
    }

    private List<CheckDecisionResult> Process(
        Commodity commodity,
        List<DecisionImportPreNotification> notifications,
        List<DefraUNVTDCHEDProfile> cheds
    )
    {
        var wrapper = new CustomsDeclarationWrapper(
            "mrn",
            new CustomsDeclaration { ClearanceRequest = new ClearanceRequest { Commodities = [commodity] } }
        );

        return _sut.Process(new DecisionContext(notifications, [wrapper], cheds), wrapper, commodity, s_h224).ToList();
    }

    private static Commodity Commodity(params ImportDocument[] documents) =>
        new()
        {
            ItemNumber = 1,
            Documents = documents,
            Checks = [s_h224],
        };

    private static ImportDocument ChedDocument(string reference) =>
        new() { DocumentCode = "N853", DocumentReference = new ImportDocumentReference(reference) };

    private static ImportDocument FisDocument(string reference) =>
        new() { DocumentCode = "C673", DocumentReference = new ImportDocumentReference(reference) };

    private static DecisionImportPreNotification IpaffsNotification() =>
        new() { Id = IpaffsChedReference, ImportNotificationType = "CVEDP" };

    private static DefraUNVTDCHEDProfile TracesChed() =>
        new()
        {
            ExchangedDocument = new ExchangedDocument { Identifier = TracesChedReference },
            SpecifiedConsignment = new Consignment(),
        };

    private sealed class SourceRecordingEngineFactory : IDecisionRulesEngineFactory
    {
        public DecisionRulesEngine Get(string source, string? notificationType) =>
            new(
                source,
                notificationType ?? "Unknown",
                [new SourceRule()],
                NullLogger<DecisionRulesEngine>.Instance,
                Substitute.For<IOptionsMonitor<DecisionRulesOptions>>()
            );
    }

    private sealed class SourceRule : IDecisionRule
    {
        public DecisionEngineResult Execute(DecisionEngineContext context, DecisionRuleDelegate next) =>
            new(DecisionCode.C07, context.Source!);
    }
}
