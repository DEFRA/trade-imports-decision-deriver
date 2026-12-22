using System.Net;
using System.Text;
using Defra.TradeImportsDataApi.Domain.CustomsDeclaration;
using Defra.TradeImportsDecisionDeriver.Deriver.Configuration;
using Defra.TradeImportsDecisionDeriver.Deriver.Decisions;
using Defra.TradeImportsDecisionDeriver.Deriver.Decisions.DecisionEngine;
using Defra.TradeImportsDecisionDeriver.Deriver.Decisions.DecisionEngine.DecisionRules.Traces;
using Defra.TradeImportsDecisionDeriver.Deriver.Matching;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Refit;
using Trade.Gateway.Api.Contract.Certificate;
using TradeImportsQuantityMgmt.Client.Clients;
using TradeImportsQuantityMgmt.Contract;

namespace Defra.TradeImportsDecisionDeriver.Deriver.Tests.Decisions.DecisionEngine.DecisionRules.Traces;

public class TracesReservationDecisionRuleTests
{
    private readonly IQuantityManagementClient _quantityManagementClient = Substitute.For<IQuantityManagementClient>();
    private readonly DecisionRuleDelegate _mockNext = Substitute.For<DecisionRuleDelegate>();

    [Fact]
    public void Execute_WhenNextResultIsNotReleaseOrHold_ReturnsNextResultWithoutReserving()
    {
        var nextResult = StubNext(DecisionCode.N01);
        var context = CreateContext();

        var result = CreateRule().Execute(context, _mockNext);

        result.Should().Be(nextResult);
        _quantityManagementClient
            .DidNotReceive()
            .PutChedReservation(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<ChedReservationRequest>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public void Execute_WhenLevel3Failed_ReturnsNextResultWithoutReserving()
    {
        var nextResult = StubNext(DecisionCode.C02);
        var context = CreateContext(level3Succeeded: false);

        var result = CreateRule().Execute(context, _mockNext);

        result.Should().Be(nextResult);
        _quantityManagementClient
            .DidNotReceive()
            .PutChedReservation(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<ChedReservationRequest>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public void Execute_WhenLevel3SucceededIsNull_ReturnsNextResultWithoutReserving()
    {
        // Level3Succeeded is only ever set to true/false once TracesCommodityQuantityCheckDecisionRule
        // actually runs its validation - if an earlier gate (e.g. Level2) short-circuited the chain first,
        // it stays null. That must be treated the same as an explicit failure, not as a pass.
        var nextResult = StubNext(DecisionCode.C02);
        var context = CreateContext(level3Succeeded: null);

        var result = CreateRule().Execute(context, _mockNext);

        result.Should().Be(nextResult);
        _quantityManagementClient
            .DidNotReceive()
            .PutChedReservation(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<ChedReservationRequest>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Theory]
    [InlineData(DecisionCode.C07)]
    [InlineData(DecisionCode.C08)]
    public void Execute_WhenCheckCodeIsIuu_ReturnsNextResultWithoutReserving(DecisionCode iuuReleaseCode)
    {
        // The IUU check (H224) is a document check, not a quantity one, so it must never place a reservation
        // even when it releases and level 3 succeeded - the H222 check for the same item does that
        var nextResult = StubNext(iuuReleaseCode);
        var context = CreateContext(checkCode: CheckCode.IuuCheckCode);

        var result = CreateRule(RuleMode.Live).Execute(context, _mockNext);

        result.Should().BeSameAs(nextResult);
        result.Code.Should().Be(iuuReleaseCode);
        result.PassiveResults.Should().BeNullOrEmpty();
        _quantityManagementClient
            .DidNotReceive()
            .PutChedReservation(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<ChedReservationRequest>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public void Execute_WhenCheckCodeIsNotIuu_Reserves()
    {
        StubNext(DecisionCode.C02);
        var context = CreateContext(checkCode: "H222");
        StubResponse(HttpStatusCode.OK, new ChedDeclarationReservation { Reserved = [], Consumed = [] });

        var result = CreateRule().Execute(context, _mockNext);

        result.Code.Should().Be(DecisionCode.C03);
        _quantityManagementClient
            .Received(1)
            .PutChedReservation(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<ChedReservationRequest>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public void Execute_WhenReservationSucceeds_ReturnsC03()
    {
        StubNext(DecisionCode.C02);
        var context = CreateContext();
        StubResponse(HttpStatusCode.OK, new ChedDeclarationReservation { Reserved = [], Consumed = [] });

        var result = CreateRule().Execute(context, _mockNext);

        result.Code.Should().Be(DecisionCode.C03);
    }

    [Fact]
    public void Execute_WhenReservationFailsAndLevel3ModeIsLive_ReturnsActiveX00Level4()
    {
        StubNext(DecisionCode.C02);
        var context = CreateContext();
        StubResponse(HttpStatusCode.BadRequest, null);

        var result = CreateRule(RuleMode.Live).Execute(context, _mockNext);

        result
            .Should()
            .Be(
                new DecisionEngineResult(
                    DecisionCode.X00,
                    nameof(TracesReservationDecisionRule),
                    DecisionInternalFurtherDetail.E40,
                    DecisionResultMode.Active,
                    DecisionRuleLevel.Level4
                )
            );
    }

    [Fact]
    public void Execute_WhenReservationFailsAndLevel3ModeIsDryRun_AddsPassiveResultToNextResult()
    {
        var nextResult = StubNext(DecisionCode.C02);
        var context = CreateContext();
        StubResponse(HttpStatusCode.BadRequest, null);

        var result = CreateRule(RuleMode.DryRun).Execute(context, _mockNext);

        result.Should().BeSameAs(nextResult);
        result.Code.Should().Be(DecisionCode.C02);
        result
            .PassiveResults?[0].Should()
            .Be(
                new DecisionEngineResult(
                    DecisionCode.X00,
                    nameof(TracesReservationDecisionRule),
                    DecisionInternalFurtherDetail.E40,
                    DecisionResultMode.Passive,
                    DecisionRuleLevel.Level4
                )
            );
    }

    [Theory]
    [InlineData("CnCodesMismatch", DecisionInternalFurtherDetail.E41)]
    [InlineData("InappropriateStatus", DecisionInternalFurtherDetail.E42)]
    [InlineData("QuantitiesInsufficient", DecisionInternalFurtherDetail.E43)]
    [InlineData("WriteOffExists", DecisionInternalFurtherDetail.E44)]
    [InlineData("LineNumbersMismatch", DecisionInternalFurtherDetail.E45)]
    [InlineData("MeasurementUnitMismatch", DecisionInternalFurtherDetail.E46)]
    [InlineData("QuantitiesCannotBeValidated", DecisionInternalFurtherDetail.E47)]
    public async Task Execute_WhenReservationFailsWithReasonAndLevel4ModeIsLive_ReturnsActiveX00WithMappedCode(
        string reason,
        DecisionInternalFurtherDetail expected
    )
    {
        StubNext(DecisionCode.C02);
        var context = CreateContext();
        await StubProblemResponse($$"""{"reason":"{{reason}}"}""");

        var result = CreateRule(RuleMode.Live).Execute(context, _mockNext);

        result
            .Should()
            .Be(
                new DecisionEngineResult(
                    DecisionCode.X00,
                    nameof(TracesReservationDecisionRule),
                    expected,
                    DecisionResultMode.Active,
                    DecisionRuleLevel.Level4
                )
            );
    }

    [Theory]
    [InlineData("CnCodesMismatch", DecisionInternalFurtherDetail.E41)]
    [InlineData("QuantitiesCannotBeValidated", DecisionInternalFurtherDetail.E47)]
    public async Task Execute_WhenReservationFailsWithReasonAndLevel4ModeIsDryRun_AddsPassiveResultWithMappedCode(
        string reason,
        DecisionInternalFurtherDetail expected
    )
    {
        var nextResult = StubNext(DecisionCode.C02);
        var context = CreateContext();
        await StubProblemResponse($$"""{"reason":"{{reason}}"}""");

        var result = CreateRule(RuleMode.DryRun).Execute(context, _mockNext);

        result.Should().BeSameAs(nextResult);
        result.Code.Should().Be(DecisionCode.C02);
        result
            .PassiveResults?[0].Should()
            .Be(
                new DecisionEngineResult(
                    DecisionCode.X00,
                    nameof(TracesReservationDecisionRule),
                    expected,
                    DecisionResultMode.Passive,
                    DecisionRuleLevel.Level4
                )
            );
    }

    [Theory]
    [InlineData("""{"reason":"LicenceHolderMismatch"}""")]
    [InlineData("{}")]
    [InlineData("")]
    [InlineData("<html>Bad Gateway</html>")]
    public async Task Execute_WhenReservationFailsWithUnmappedOrMissingReason_ReturnsE40(string body)
    {
        StubNext(DecisionCode.C02);
        var context = CreateContext();
        await StubProblemResponse(body);

        var result = CreateRule(RuleMode.Live).Execute(context, _mockNext);

        result.FurtherDetail.Should().Be(DecisionInternalFurtherDetail.E40);
    }

    [Fact]
    public void Execute_PutsReservationAgainstChedAndMrn()
    {
        StubNext(DecisionCode.C02);
        var context = CreateContext();
        StubResponse(HttpStatusCode.OK, new ChedDeclarationReservation { Reserved = [], Consumed = [] });

        CreateRule().Execute(context, _mockNext);

        _quantityManagementClient
            .Received(1)
            .PutChedReservation(
                "CHEDP.GB.2025.1234567",
                "mrn",
                Arg.Any<ChedReservationRequest>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public void Execute_WhenNetMassPresent_BuildsItemFromWeight()
    {
        StubNext(DecisionCode.C02);
        var context = CreateContext(netMass: 100, supplementaryUnits: 999);
        var capturedRequest = StubResponseAndCapture(HttpStatusCode.OK);

        CreateRule().Execute(context, _mockNext);

        capturedRequest.Request.Should().NotBeNull();
        capturedRequest.Request!.Items.Should().ContainSingle();
        var item = capturedRequest.Request.Items[0];
        item.GoodsItemNumber.Should().Be(1);
        item.CertificateLineNumber.Should().Be(1);
        item.ClassCode.Should().Be("0207146000");
        item.NetWeightQuantity.Should().Be(100);
        item.NetWeightUnitOfMeasure.Should().Be(UniversalUnitOfMeasureType.KGM);
    }

    [Fact]
    public void Execute_WhenNetMassAbsent_FallsBackToSupplementaryUnits()
    {
        StubNext(DecisionCode.C02);
        var context = CreateContext(netMass: null, supplementaryUnits: 42);
        var capturedRequest = StubResponseAndCapture(HttpStatusCode.OK);

        CreateRule().Execute(context, _mockNext);

        capturedRequest.Request.Should().NotBeNull();
        var item = capturedRequest.Request!.Items.Should().ContainSingle().Subject;
        item.NetWeightQuantity.Should().Be(42);
        item.NetWeightUnitOfMeasure.Should().Be(UniversalUnitOfMeasureType.KGM);
    }

    [Theory]
    [InlineData("KGM", null, UniversalUnitOfMeasureType.KGM)]
    [InlineData("KGM", "H87", UniversalUnitOfMeasureType.KGM)]
    [InlineData("GRM", null, UniversalUnitOfMeasureType.KGM)]
    [InlineData(null, null, UniversalUnitOfMeasureType.KGM)]
    public void Execute_WhenTradeLineItemUsesNetWeight_SetsNetWeightFields(
        string? netWeightUnitCode,
        string? netVolumeUnitCode,
        UniversalUnitOfMeasureType expected
    )
    {
        StubNext(DecisionCode.C02);
        var context = CreateContext(netWeightUnitCode: netWeightUnitCode, netVolumeUnitCode: netVolumeUnitCode);
        var capturedRequest = StubResponseAndCapture(HttpStatusCode.OK);

        CreateRule().Execute(context, _mockNext);

        capturedRequest.Request.Should().NotBeNull();
        var item = capturedRequest.Request!.Items.Should().ContainSingle().Subject;
        item.NetWeightQuantity.Should().Be(100);
        item.NetWeightUnitOfMeasure.Should().Be(expected);
        item.NetVolumeQuantity.Should().BeNull();
        item.NetVolumeUnitOfMeasure.Should().BeNull();
    }

    [Theory]
    [InlineData("H87", UniversalUnitOfMeasureType.H87)]
    [InlineData("h87", UniversalUnitOfMeasureType.H87)]
    [InlineData("UNKNOWN", UniversalUnitOfMeasureType.KGM)]
    public void Execute_WhenTradeLineItemUsesNetVolume_SetsNetVolumeFields(
        string netVolumeUnitCode,
        UniversalUnitOfMeasureType expected
    )
    {
        StubNext(DecisionCode.C02);
        var context = CreateContext(supplementaryUnits: 25, netVolumeUnitCode: netVolumeUnitCode);
        var capturedRequest = StubResponseAndCapture(HttpStatusCode.OK);

        CreateRule().Execute(context, _mockNext);

        capturedRequest.Request.Should().NotBeNull();
        var item = capturedRequest.Request!.Items.Should().ContainSingle().Subject;
        item.NetVolumeQuantity.Should().Be(25);
        item.NetVolumeUnitOfMeasure.Should().Be(expected);
        item.NetWeightQuantity.Should().BeNull();
        item.NetWeightUnitOfMeasure.Should().BeNull();
    }

    [Fact]
    public void Execute_WhenTradeLineItemUsesNetVolume_TakesQuantityFromSupplementaryUnitsNotNetMass()
    {
        StubNext(DecisionCode.C02);
        var context = CreateContext(netMass: 75, supplementaryUnits: 25, netVolumeUnitCode: "H87");
        var capturedRequest = StubResponseAndCapture(HttpStatusCode.OK);

        CreateRule().Execute(context, _mockNext);

        capturedRequest.Request.Should().NotBeNull();
        var item = capturedRequest.Request!.Items.Should().ContainSingle().Subject;
        item.NetVolumeQuantity.Should().Be(25);
        item.NetVolumeUnitOfMeasure.Should().Be(UniversalUnitOfMeasureType.H87);
    }

    [Fact]
    public void Execute_WhenTradeLineItemUsesNetVolumeAndNoSupplementaryUnits_ExcludesItem()
    {
        StubNext(DecisionCode.C02);
        var context = CreateContext(netMass: 75, supplementaryUnits: null, netVolumeUnitCode: "H87");
        var capturedRequest = StubResponseAndCapture(HttpStatusCode.OK);

        CreateRule().Execute(context, _mockNext);

        capturedRequest.Request.Should().NotBeNull();
        capturedRequest.Request!.Items.Should().BeEmpty();
    }

    [Fact]
    public void Execute_WhenNoWeightOrSupplementaryUnits_ExcludesItem()
    {
        StubNext(DecisionCode.C02);
        var context = CreateContext(netMass: null, supplementaryUnits: null);
        var capturedRequest = StubResponseAndCapture(HttpStatusCode.OK);

        CreateRule().Execute(context, _mockNext);

        capturedRequest.Request.Should().NotBeNull();
        capturedRequest.Request!.Items.Should().BeEmpty();
    }

    [Fact]
    public void Execute_WhenCommodityCodeDoesNotMatch_ExcludesItem()
    {
        StubNext(DecisionCode.C02);
        var context = CreateContext(taricCommodityCode: "9999999999");
        var capturedRequest = StubResponseAndCapture(HttpStatusCode.OK);

        CreateRule().Execute(context, _mockNext);

        capturedRequest.Request.Should().NotBeNull();
        capturedRequest.Request!.Items.Should().BeEmpty();
    }

    [Fact]
    public void Execute_WhenDocumentReferenceDoesNotMatch_ExcludesItem()
    {
        StubNext(DecisionCode.C02);
        var context = CreateContext(documentReference: "9999999");
        var capturedRequest = StubResponseAndCapture(HttpStatusCode.OK);

        CreateRule().Execute(context, _mockNext);

        capturedRequest.Request.Should().NotBeNull();
        capturedRequest.Request!.Items.Should().BeEmpty();
    }

    [Fact]
    public void Execute_WhenNoConsignmentItemsOnChed_SendsEmptyItems()
    {
        StubNext(DecisionCode.C02);
        var context = CreateContext(includeConsignmentItem: false);
        var capturedRequest = StubResponseAndCapture(HttpStatusCode.OK);

        CreateRule().Execute(context, _mockNext);

        capturedRequest.Request.Should().NotBeNull();
        capturedRequest.Request!.Items.Should().BeEmpty();
    }

    [Fact]
    public void Execute_WhenChedHasMultipleConsignmentItems_BuildsAnItemForEachMatch()
    {
        StubNext(DecisionCode.C02);

        var chedIdentifier = "CHEDP.GB.2025.1234567";
        var ched = new DefraUNVTDCHEDProfile()
        {
            ExchangedDocument = new ExchangedDocument() { Identifier = chedIdentifier },
            SpecifiedConsignment = new Consignment()
            {
                IncludedConsignmentItem =
                [
                    new ConsignmentItem()
                    {
                        IncludedTradeLineItem =
                        [
                            new TradeLineItem()
                            {
                                SequenceNumeric = 1,
                                ApplicableClassification =
                                [
                                    new ApplicableClassification() { ClassCode = new CodedValue { Value = "0101" } },
                                ],
                            },
                        ],
                    },
                    new ConsignmentItem()
                    {
                        IncludedTradeLineItem =
                        [
                            new TradeLineItem()
                            {
                                SequenceNumeric = 2,
                                ApplicableClassification =
                                [
                                    new ApplicableClassification() { ClassCode = new CodedValue { Value = "0202" } },
                                ],
                            },
                        ],
                    },
                ],
            },
        };

        var document = new ImportDocument()
        {
            DocumentCode = "C640",
            DocumentReference = new ImportDocumentReference("1234567"),
        };

        var customsDeclaration = new CustomsDeclarationWrapper(
            "mrn",
            new CustomsDeclaration()
            {
                ClearanceRequest = new ClearanceRequest()
                {
                    Commodities =
                    [
                        new Commodity()
                        {
                            ItemNumber = 1,
                            TaricCommodityCode = "0101010000",
                            NetMass = 10,
                            Documents = [document],
                        },
                        new Commodity()
                        {
                            ItemNumber = 2,
                            TaricCommodityCode = "0202020000",
                            NetMass = 20,
                            Documents = [document],
                        },
                    ],
                },
            }
        );

        var context = new DecisionEngineContext(
            new DecisionContext([], [customsDeclaration], [ched]),
            new DecisionRulesOptions(),
            null!,
            customsDeclaration,
            customsDeclaration.CustomsDeclaration.ClearanceRequest!.Commodities![0],
            new CheckCode() { Value = "H222" },
            document,
            ched
        )
        {
            Logger = NullLogger.Instance,
            Level3Succeeded = true,
        };

        var capturedRequest = StubResponseAndCapture(HttpStatusCode.OK);

        CreateRule().Execute(context, _mockNext);

        capturedRequest.Request.Should().NotBeNull();
        capturedRequest.Request!.Items.Should().HaveCount(2);
        capturedRequest.Request.Items.Should().Contain(i => i.GoodsItemNumber == 1 && i.NetWeightQuantity == 10);
        capturedRequest.Request.Items.Should().Contain(i => i.GoodsItemNumber == 2 && i.NetWeightQuantity == 20);
    }

    [Fact]
    public void Execute_WhenSameChedAndMrnRunForMultipleChecksAndDocumentsInOneRun_ReservesOnce()
    {
        // Mirrors CheckProcessor: one engine context per check x document, all sharing the run's DecisionContext.
        // e.g. CHEDPP with H218 + H219 checks and the C085 document listed twice -> 4 engine runs.
        StubNext(DecisionCode.C02);
        StubResponse(HttpStatusCode.OK, new ChedDeclarationReservation { Reserved = [], Consumed = [] });
        var first = CreateContext();
        var contexts = new[]
        {
            first,
            first with
            {
                CheckCode = new CheckCode { Value = "H219" },
            },
            first with
            {
                ImportDocument = new ImportDocument { DocumentCode = "C640" },
            },
            first with
            {
                CheckCode = new CheckCode { Value = "H219" },
                ImportDocument = new ImportDocument { DocumentCode = "C640" },
            },
        };
        var rule = CreateRule();

        var results = contexts.Select(c => rule.Execute(c, _mockNext)).ToList();

        results.Should().AllSatisfy(r => r.Code.Should().Be(DecisionCode.C03));
        _quantityManagementClient
            .Received(1)
            .PutChedReservation(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<ChedReservationRequest>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task Execute_WhenReservationFailedEarlierInRun_ReusesFailureWithoutReserving()
    {
        StubNext(DecisionCode.C02);
        await StubProblemResponse("""{"reason":"QuantitiesInsufficient"}""");
        var first = CreateContext();
        var second = first with { CheckCode = new CheckCode { Value = "H219" } };
        var rule = CreateRule(RuleMode.Live);

        var firstResult = rule.Execute(first, _mockNext);
        var secondResult = rule.Execute(second, _mockNext);

        var expected = new DecisionEngineResult(
            DecisionCode.X00,
            nameof(TracesReservationDecisionRule),
            DecisionInternalFurtherDetail.E43,
            DecisionResultMode.Active,
            DecisionRuleLevel.Level4
        );
        firstResult.Should().Be(expected);
        secondResult.Should().Be(expected);
        _ = _quantityManagementClient
            .Received(1)
            .PutChedReservation(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<ChedReservationRequest>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public void Execute_WhenDeclarationItemsShareChedLineAndCommodityCode_ReservesEveryItem()
    {
        StubNext(DecisionCode.C02);
        var context = CreateContext();
        var clearanceRequest = context.ClearanceRequest.CustomsDeclaration.ClearanceRequest!;
        var firstItem = context.Commodity;
        clearanceRequest.Commodities =
        [
            firstItem,
            new Commodity()
            {
                ItemNumber = 2,
                TaricCommodityCode = firstItem.TaricCommodityCode,
                NetMass = 50,
                Documents = firstItem.Documents,
            },
        ];

        var capturedRequest = StubResponseAndCapture(HttpStatusCode.OK);

        CreateRule().Execute(context, _mockNext);

        capturedRequest.Request.Should().NotBeNull();
        capturedRequest.Request!.Items.Select(item => item.GoodsItemNumber).Should().BeEquivalentTo([1, 2]);
        capturedRequest
            .Request.Items.Should()
            .ContainSingle(item => item.GoodsItemNumber == 1 && item.NetWeightQuantity == 100);
        capturedRequest
            .Request.Items.Should()
            .ContainSingle(item => item.GoodsItemNumber == 2 && item.NetWeightQuantity == 50);
        capturedRequest
            .Request.Items.Should()
            .AllSatisfy(item =>
            {
                item.CertificateLineNumber.Should().Be(1);
                item.ClassCode.Should().Be("0207146000");
            });
    }

    [Fact]
    public void Execute_WhenSharedCommodityCodeItemHasNoQuantity_StillReservesTheRemainingItems()
    {
        // A quantity-less item must only skip itself, not the rest of the items on the CHED line
        StubNext(DecisionCode.C02);
        var context = CreateContext();
        var firstItem = context.Commodity;
        SetCommodities(
            context,
            firstItem,
            CreateMatchingCommodity(firstItem, itemNumber: 2, netMass: null),
            CreateMatchingCommodity(firstItem, itemNumber: 3, netMass: 30)
        );
        var capturedRequest = StubResponseAndCapture(HttpStatusCode.OK);

        CreateRule().Execute(context, _mockNext);

        capturedRequest.Request.Should().NotBeNull();
        capturedRequest.Request!.Items.Select(item => item.GoodsItemNumber).Should().BeEquivalentTo([1, 3]);
    }

    [Fact]
    public void Execute_WhenSharedCommodityCodeItemReferencesAnotherChed_ReservesOnlyItemsForThisChed()
    {
        StubNext(DecisionCode.C02);
        var context = CreateContext();
        var firstItem = context.Commodity;
        var otherChedItem = CreateMatchingCommodity(firstItem, itemNumber: 2, netMass: 50);
        otherChedItem.Documents =
        [
            new ImportDocument() { DocumentCode = "C640", DocumentReference = new ImportDocumentReference("7654321") },
        ];
        SetCommodities(
            context,
            firstItem,
            otherChedItem,
            CreateMatchingCommodity(firstItem, itemNumber: 3, netMass: 30)
        );
        var capturedRequest = StubResponseAndCapture(HttpStatusCode.OK);

        CreateRule().Execute(context, _mockNext);

        capturedRequest.Request.Should().NotBeNull();
        capturedRequest.Request!.Items.Select(item => item.GoodsItemNumber).Should().BeEquivalentTo([1, 3]);
    }

    [Fact]
    public void Execute_WhenSharedCommodityCodeItemsUseNetVolume_ReservesEveryItemFromSupplementaryUnits()
    {
        StubNext(DecisionCode.C02);
        var context = CreateContext(netMass: 75, supplementaryUnits: 25, netVolumeUnitCode: "H87");
        var firstItem = context.Commodity;
        var secondItem = CreateMatchingCommodity(firstItem, itemNumber: 2, netMass: 40);
        secondItem.SupplementaryUnits = 10;
        SetCommodities(context, firstItem, secondItem);
        var capturedRequest = StubResponseAndCapture(HttpStatusCode.OK);

        CreateRule().Execute(context, _mockNext);

        capturedRequest.Request.Should().NotBeNull();
        capturedRequest.Request!.Items.Should().HaveCount(2);
        capturedRequest
            .Request.Items.Should()
            .ContainSingle(item => item.GoodsItemNumber == 1 && item.NetVolumeQuantity == 25);
        capturedRequest
            .Request.Items.Should()
            .ContainSingle(item => item.GoodsItemNumber == 2 && item.NetVolumeQuantity == 10);
        capturedRequest
            .Request.Items.Should()
            .AllSatisfy(item =>
            {
                item.NetVolumeUnitOfMeasure.Should().Be(UniversalUnitOfMeasureType.H87);
                item.NetWeightQuantity.Should().BeNull();
            });
    }

    [Fact]
    public void Execute_WhenChedHasMultipleLinesAndSomeItemsShareACommodityCode_ReservesEachItemAgainstItsLine()
    {
        StubNext(DecisionCode.C02);
        var context = CreateContext(
            additionalTradeLineItems:
            [
                new TradeLineItem()
                {
                    SequenceNumeric = 2,
                    ApplicableClassification =
                    [
                        new ApplicableClassification() { ClassCode = new CodedValue { Value = "0202" } },
                    ],
                },
            ]
        );
        var firstItem = context.Commodity;
        var otherLineItem = CreateMatchingCommodity(firstItem, itemNumber: 3, netMass: 30);
        otherLineItem.TaricCommodityCode = "0202020000";
        SetCommodities(
            context,
            firstItem,
            CreateMatchingCommodity(firstItem, itemNumber: 2, netMass: 50),
            otherLineItem
        );
        var capturedRequest = StubResponseAndCapture(HttpStatusCode.OK);

        CreateRule().Execute(context, _mockNext);

        capturedRequest.Request.Should().NotBeNull();
        capturedRequest
            .Request!.Items.Select(item => (item.GoodsItemNumber, item.CertificateLineNumber))
            .Should()
            .BeEquivalentTo([(1, 1), (2, 1), (3, 2)]);
    }

    [Fact]
    public void Execute_WhenDeclarationItemsMatchSeveralChedLines_AllocatesTheMrnTotalOnceAcrossTheLines()
    {
        // MRN items of 49 and 1 against CHED lines of 100 and 50 for the same commodity code reserve 50 in all,
        // not the MRN total against every line
        StubNext(DecisionCode.C02);
        var context = CreateContextWithSecondWeightLine(secondLineWeight: "50");
        var firstItem = context.Commodity;
        SetCommodities(
            context,
            CreateMatchingCommodity(firstItem, itemNumber: 1, netMass: 49),
            CreateMatchingCommodity(firstItem, itemNumber: 2, netMass: 1)
        );
        var capturedRequest = StubResponseAndCapture(HttpStatusCode.OK);

        CreateRule().Execute(context, _mockNext);

        capturedRequest.Request.Should().NotBeNull();
        capturedRequest
            .Request!.Items.Select(item => (item.GoodsItemNumber, item.CertificateLineNumber, item.NetWeightQuantity))
            .Should()
            .BeEquivalentTo([(1, 1, (decimal?)49), (2, 1, (decimal?)1)]);
    }

    [Fact]
    public void Execute_WhenDeclarationExceedsTheFirstChedLine_SplitsTheRemainderOntoTheNextLine()
    {
        StubNext(DecisionCode.C02);
        var context = CreateContextWithSecondWeightLine(secondLineWeight: "50");
        var firstItem = context.Commodity;
        SetCommodities(
            context,
            CreateMatchingCommodity(firstItem, itemNumber: 1, netMass: 80),
            CreateMatchingCommodity(firstItem, itemNumber: 2, netMass: 40)
        );
        var capturedRequest = StubResponseAndCapture(HttpStatusCode.OK);

        CreateRule().Execute(context, _mockNext);

        capturedRequest.Request.Should().NotBeNull();
        capturedRequest
            .Request!.Items.Select(item => (item.GoodsItemNumber, item.CertificateLineNumber, item.NetWeightQuantity))
            .Should()
            .BeEquivalentTo([(1, 1, (decimal?)80), (2, 1, (decimal?)20), (2, 2, (decimal?)20)]);
    }

    [Fact]
    public void Execute_WhenDeclarationExceedsEveryChedLine_PutsTheExcessOnTheLastLineSoItIsStillReserved()
    {
        StubNext(DecisionCode.C02);
        var context = CreateContextWithSecondWeightLine(secondLineWeight: "50");
        var firstItem = context.Commodity;
        SetCommodities(
            context,
            CreateMatchingCommodity(firstItem, itemNumber: 1, netMass: 120),
            CreateMatchingCommodity(firstItem, itemNumber: 2, netMass: 40)
        );
        var capturedRequest = StubResponseAndCapture(HttpStatusCode.OK);

        CreateRule().Execute(context, _mockNext);

        capturedRequest.Request.Should().NotBeNull();
        capturedRequest
            .Request!.Items.Select(item => (item.GoodsItemNumber, item.CertificateLineNumber, item.NetWeightQuantity))
            .Should()
            .BeEquivalentTo([(1, 1, (decimal?)100), (1, 2, (decimal?)20), (2, 2, (decimal?)40)]);
        capturedRequest.Request.Items.Sum(item => item.NetWeightQuantity).Should().Be(160);
    }

    [Fact]
    public void Execute_WhenChedLineWeightIsNotInKgm_ConvertsItBeforeAllocating()
    {
        StubNext(DecisionCode.C02);
        var context = CreateContextWithSecondWeightLine(secondLineWeight: "50");
        var tradeLineItems = context.Ched!.SpecifiedConsignment!.IncludedConsignmentItem![0].IncludedTradeLineItem!;
        tradeLineItems[0] = new TradeLineItem()
        {
            SequenceNumeric = 1,
            ApplicableClassification = tradeLineItems[0].ApplicableClassification,
            NetWeight = new UneceWeightMeasure() { Content = "0.03", UnitCode = "TNE" },
        };
        var firstItem = context.Commodity;
        SetCommodities(context, CreateMatchingCommodity(firstItem, itemNumber: 1, netMass: 50));
        var capturedRequest = StubResponseAndCapture(HttpStatusCode.OK);

        CreateRule().Execute(context, _mockNext);

        capturedRequest.Request.Should().NotBeNull();
        capturedRequest
            .Request!.Items.Select(item => (item.GoodsItemNumber, item.CertificateLineNumber, item.NetWeightQuantity))
            .Should()
            .BeEquivalentTo([(1, 1, (decimal?)30), (1, 2, (decimal?)20)]);
    }

    private static DecisionEngineContext CreateContextWithSecondWeightLine(string secondLineWeight)
    {
        return CreateContext(
            netWeightUnitCode: "KGM",
            additionalTradeLineItems:
            [
                new TradeLineItem()
                {
                    SequenceNumeric = 2,
                    ApplicableClassification =
                    [
                        new ApplicableClassification() { ClassCode = new CodedValue { Value = "0207146000" } },
                    ],
                    NetWeight = new UneceWeightMeasure() { Content = secondLineWeight, UnitCode = "KGM" },
                },
            ]
        );
    }

    private static void SetCommodities(DecisionEngineContext context, params Commodity[] commodities)
    {
        context.ClearanceRequest.CustomsDeclaration.ClearanceRequest!.Commodities = commodities;
    }

    private static Commodity CreateMatchingCommodity(Commodity template, int itemNumber, decimal? netMass)
    {
        return new Commodity()
        {
            ItemNumber = itemNumber,
            TaricCommodityCode = template.TaricCommodityCode,
            NetMass = netMass,
            Documents = template.Documents,
        };
    }

    [Fact]
    public void Execute_WhenDifferentMrnInSameRun_ReservesForEach()
    {
        StubNext(DecisionCode.C02);
        StubResponse(HttpStatusCode.OK, new ChedDeclarationReservation { Reserved = [], Consumed = [] });
        var first = CreateContext();
        var second = first with
        {
            ClearanceRequest = new CustomsDeclarationWrapper("mrn2", first.ClearanceRequest.CustomsDeclaration),
        };
        var rule = CreateRule();

        rule.Execute(first, _mockNext);
        rule.Execute(second, _mockNext);

        _quantityManagementClient
            .Received(1)
            .PutChedReservation(
                "CHEDP.GB.2025.1234567",
                "mrn",
                Arg.Any<ChedReservationRequest>(),
                Arg.Any<CancellationToken>()
            );
        _quantityManagementClient
            .Received(1)
            .PutChedReservation(
                "CHEDP.GB.2025.1234567",
                "mrn2",
                Arg.Any<ChedReservationRequest>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public void Execute_WhenSeparateDecisionRuns_ReservesInEachRun()
    {
        StubNext(DecisionCode.C02);
        StubResponse(HttpStatusCode.OK, new ChedDeclarationReservation { Reserved = [], Consumed = [] });
        var rule = CreateRule();

        rule.Execute(CreateContext(), _mockNext);
        rule.Execute(CreateContext(), _mockNext);

        _quantityManagementClient
            .Received(2)
            .PutChedReservation(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<ChedReservationRequest>(),
                Arg.Any<CancellationToken>()
            );
    }

    private TracesReservationDecisionRule CreateRule(RuleMode level4Mode = RuleMode.DryRun)
    {
        return new TracesReservationDecisionRule(
            _quantityManagementClient,
            Options.Create(
                new DecisionRulesOptions() { Traces = new DecisionRulesSourceOptions() { Level4Mode = level4Mode } }
            )
        );
    }

    private DecisionEngineResult StubNext(DecisionCode code)
    {
        var result = new DecisionEngineResult(code, "Next");
        _mockNext.Invoke(Arg.Any<DecisionEngineContext>()).Returns(result);
        return result;
    }

    private void StubResponse(HttpStatusCode statusCode, ChedDeclarationReservation? content)
    {
        _quantityManagementClient
            .PutChedReservation(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<ChedReservationRequest>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new ApiResponse<ChedDeclarationReservation>(new HttpResponseMessage(statusCode), content!, null!, null!)
            );
    }

    private async Task StubProblemResponse(string body)
    {
        var settings = new RefitSettings();
        var responseMessage = new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/problem+json"),
        };
        var error = await ApiException.Create(
            new HttpRequestMessage(HttpMethod.Put, "http://localhost/reservation"),
            HttpMethod.Put,
            responseMessage,
            settings
        );

        _quantityManagementClient
            .PutChedReservation(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<ChedReservationRequest>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new ApiResponse<ChedDeclarationReservation>(responseMessage, null!, settings, error));
    }

    private CapturedRequest StubResponseAndCapture(HttpStatusCode statusCode)
    {
        var captured = new CapturedRequest();
        _quantityManagementClient
            .PutChedReservation(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Do<ChedReservationRequest>(r => captured.Request = r),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new ApiResponse<ChedDeclarationReservation>(
                    new HttpResponseMessage(statusCode),
                    new ChedDeclarationReservation { Reserved = [], Consumed = [] },
                    null!,
                    null!
                )
            );
        return captured;
    }

    private sealed class CapturedRequest
    {
        public ChedReservationRequest? Request { get; set; }
    }

    private static DecisionEngineContext CreateContext(
        decimal? netMass = 100,
        decimal? supplementaryUnits = null,
        string taricCommodityCode = "0207146000",
        string documentReference = "1234567",
        bool includeConsignmentItem = true,
        bool? level3Succeeded = true,
        string? netWeightUnitCode = null,
        string? netVolumeUnitCode = null,
        string checkCode = "H222",
        TradeLineItem[]? additionalTradeLineItems = null
    )
    {
        const string chedIdentifier = "CHEDP.GB.2025.1234567";

        var netWeight =
            netWeightUnitCode == null
                ? null
                : new UneceWeightMeasure() { Content = "100", UnitCode = netWeightUnitCode };
        var netVolume =
            netVolumeUnitCode == null ? null : new UneceMeasure() { Content = "100", UnitCode = netVolumeUnitCode };

        var ched = new DefraUNVTDCHEDProfile()
        {
            ExchangedDocument = new ExchangedDocument() { Identifier = chedIdentifier },
            SpecifiedConsignment = new Consignment()
            {
                IncludedConsignmentItem = includeConsignmentItem
                    ?
                    [
                        new ConsignmentItem()
                        {
                            IncludedTradeLineItem =
                            [
                                new TradeLineItem()
                                {
                                    SequenceNumeric = 1,
                                    ApplicableClassification =
                                    [
                                        new ApplicableClassification()
                                        {
                                            ClassCode = new CodedValue { Value = "0207146000" },
                                        },
                                    ],
                                    NetWeight = netWeight,
                                    NetVolume = netVolume,
                                },
                                .. additionalTradeLineItems ?? [],
                            ],
                        },
                    ]
                    : [],
            },
        };

        var document = new ImportDocument()
        {
            DocumentCode = "C640",
            DocumentReference = new ImportDocumentReference("1234567"),
        };

        var customsDeclaration = new CustomsDeclarationWrapper(
            "mrn",
            new CustomsDeclaration()
            {
                ClearanceRequest = new ClearanceRequest()
                {
                    Commodities =
                    [
                        new Commodity()
                        {
                            ItemNumber = 1,
                            TaricCommodityCode = taricCommodityCode,
                            NetMass = netMass,
                            SupplementaryUnits = supplementaryUnits,
                            Documents =
                            [
                                new ImportDocument()
                                {
                                    DocumentCode = "C640",
                                    DocumentReference = new ImportDocumentReference(documentReference),
                                },
                            ],
                        },
                    ],
                },
            }
        );

        return new DecisionEngineContext(
            new DecisionContext([], [customsDeclaration], [ched]),
            new DecisionRulesOptions(),
            null!,
            customsDeclaration,
            customsDeclaration.CustomsDeclaration.ClearanceRequest!.Commodities![0],
            new CheckCode() { Value = checkCode },
            document,
            ched
        )
        {
            Logger = NullLogger.Instance,
            Level3Succeeded = level3Succeeded,
        };
    }
}
