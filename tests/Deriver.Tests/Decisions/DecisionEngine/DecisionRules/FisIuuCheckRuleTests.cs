using Defra.TradeImportsDataApi.Api.Client;
using Defra.TradeImportsDataApi.Domain.CustomsDeclaration;
using Defra.TradeImportsDataApi.Domain.Iuu;
using Defra.TradeImportsDecisionDeriver.Deriver.Configuration;
using Defra.TradeImportsDecisionDeriver.Deriver.Decisions;
using Defra.TradeImportsDecisionDeriver.Deriver.Decisions.DecisionEngine;
using Defra.TradeImportsDecisionDeriver.Deriver.Decisions.DecisionEngine.DecisionRules;
using Defra.TradeImportsDecisionDeriver.Deriver.Matching;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Defra.TradeImportsDecisionDeriver.Deriver.Tests.Decisions.DecisionEngine.DecisionRules;

public class FisIuuCheckRuleTests
{
    private const string IuuDocumentCode = "C673";
    private const string FisReference = "GBN-FIS-26-PG0JKM";

    private readonly ITradeImportsDataApiClient _apiClient = Substitute.For<ITradeImportsDataApiClient>();
    private readonly FisIuuCheckRule _rule;
    private readonly DecisionRuleDelegate _mockNext = Substitute.For<DecisionRuleDelegate>();

    public FisIuuCheckRuleTests()
    {
        _rule = new FisIuuCheckRule(_apiClient);
    }

    [Fact]
    public void Execute_WhenCheckCodeIsNotIuu_CallsNextDelegate()
    {
        var c = CreateContext(new CheckCode { Value = "H222" }, CreateFisDocument(FisReference));

        _rule.Execute(c, _mockNext);

        _mockNext.Received(1).Invoke(Arg.Any<DecisionEngineContext>());
        _apiClient.DidNotReceiveWithAnyArgs().GetIuuNotification(default!, default);
    }

    [Fact]
    public void Execute_WhenNoDocument_ReturnsX00_E76()
    {
        var c = CreateContext(new CheckCode { Value = CheckCode.IuuCheckCode }, null);

        var result = _rule.Execute(c, _mockNext);

        result
            .Should()
            .BeEquivalentTo(
                new DecisionEngineResult(DecisionCode.X00, nameof(FisIuuCheckRule), DecisionInternalFurtherDetail.E76)
            );
        _apiClient.DidNotReceiveWithAnyArgs().GetIuuNotification(default!, default);
    }

    [Theory]
    [InlineData("C673", "GBIUU12345")]
    [InlineData("C673", "GBN-FIS-26-PG0JL")]
    [InlineData("C673", "GBN-FIS-26-PG0JKI")]
    [InlineData("C673", "GBN-FIS-26-PG0JKL")]
    [InlineData("N853", "CHEDP.GB.2025.1234567")]
    public void Execute_WhenDocumentIsNotAFisReference_ReturnsX00_E76(string documentCode, string reference)
    {
        var c = CreateContext(
            new CheckCode { Value = CheckCode.IuuCheckCode },
            new ImportDocument
            {
                DocumentCode = documentCode,
                DocumentReference = new ImportDocumentReference(reference),
            }
        );

        var result = _rule.Execute(c, _mockNext);

        result
            .Should()
            .BeEquivalentTo(
                new DecisionEngineResult(DecisionCode.X00, nameof(FisIuuCheckRule), DecisionInternalFurtherDetail.E76)
            );
        _apiClient.DidNotReceiveWithAnyArgs().GetIuuNotification(default!, default);
    }

    [Theory]
    [InlineData(ControlAuthorityIuuOption.IUUOK, DecisionCode.C07)]
    [InlineData(ControlAuthorityIuuOption.IUUNotCompliant, DecisionCode.N07)]
    [InlineData(ControlAuthorityIuuOption.IUUNA, DecisionCode.C08)]
    [InlineData(null, DecisionCode.H02, DecisionInternalFurtherDetail.E93)]
    public void Execute_WhenFisNotificationFound_ReturnsDecisionFromNotification(
        string? iuuOption,
        DecisionCode expectedCode,
        DecisionInternalFurtherDetail? expectedDetail = null
    )
    {
        var c = CreateContext(new CheckCode { Value = CheckCode.IuuCheckCode }, CreateFisDocument(FisReference));

        _apiClient
            .GetIuuNotification(FisReference, Arg.Any<CancellationToken>())
            .Returns(CreateIuuNotificationResponse(FisReference, iuuOption!));

        var result = _rule.Execute(c, _mockNext);

        result.Should().BeEquivalentTo(new DecisionEngineResult(expectedCode, nameof(FisIuuCheckRule), expectedDetail));
        _mockNext.DidNotReceiveWithAnyArgs().Invoke(Arg.Any<DecisionEngineContext>());
    }

    [Fact]
    public void Execute_WhenFisNotificationNotFound_ReturnsX00_E76()
    {
        var c = CreateContext(new CheckCode { Value = CheckCode.IuuCheckCode }, CreateFisDocument(FisReference));

        var result = _rule.Execute(c, _mockNext);

        result
            .Should()
            .BeEquivalentTo(
                new DecisionEngineResult(DecisionCode.X00, nameof(FisIuuCheckRule), DecisionInternalFurtherDetail.E76)
            );
        _apiClient.Received(1).GetIuuNotification(FisReference, Arg.Any<CancellationToken>());
    }

    private static ImportDocument CreateFisDocument(string reference) =>
        new() { DocumentCode = IuuDocumentCode, DocumentReference = new ImportDocumentReference(reference) };

    private static IuuNotificationResponse CreateIuuNotificationResponse(string reference, string iuuOption) =>
        new(
            new IuuNotification
            {
                Reference = reference,
                IuuOption = iuuOption,
                LastUpdated = DateTime.UtcNow,
            },
            DateTime.UtcNow,
            DateTime.UtcNow,
            "etag"
        );

    private static DecisionEngineContext CreateContext(CheckCode checkCode, ImportDocument? document) =>
        new(
            new DecisionContext([], [], []),
            new DecisionRulesOptions(),
            null!,
            new CustomsDeclarationWrapper("mrn", new CustomsDeclaration()),
            new Commodity { Documents = document is null ? [] : [document] },
            checkCode,
            document,
            null
        )
        {
            Logger = NullLogger.Instance,
        };
}
