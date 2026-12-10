using System.Collections.Concurrent;
using Defra.TradeImportsDataApi.Domain.Ipaffs.Constants;
using Defra.TradeImportsDecisionDeriver.Deriver.Configuration;
using Defra.TradeImportsDecisionDeriver.Deriver.Decisions.DecisionEngine.DecisionRules;
using Defra.TradeImportsDecisionDeriver.Deriver.Decisions.DecisionEngine.DecisionRules.Traces;
using Microsoft.Extensions.Options;

namespace Defra.TradeImportsDecisionDeriver.Deriver.Decisions.DecisionEngine;

public interface IDecisionRulesEngineFactory
{
    DecisionRulesEngine Get(string source, string? notificationType);
}

public sealed class DecisionRulesEngineFactory(IServiceProvider serviceProvider) : IDecisionRulesEngineFactory
{
    private readonly ConcurrentDictionary<string, DecisionRulesEngine> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly IOptionsMonitor<DecisionRulesOptions> _options = serviceProvider.GetRequiredService<
        IOptionsMonitor<DecisionRulesOptions>
    >();
    private readonly ILogger<DecisionRulesEngine> _logger = serviceProvider.GetRequiredService<
        ILogger<DecisionRulesEngine>
    >();

    public DecisionRulesEngine Get(string source, string? notificationType)
    {
        var key = $"{source}_{notificationType ?? "Unknown"}";

        // Use a switch or mapping based on notificationType to resolve the correct set of rules.
        return _cache.GetOrAdd(
            key,
            k =>
            {
                if (source == Constants.IuuSource.Fis)
                {
                    return CreateEngineForFis(notificationType ?? "Unknown");
                }

                return notificationType switch
                {
                    ImportNotificationType.Cveda => source == Constants.ChedSource.Traces
                        ? CreateEngineForTracesCveda(notificationType)
                        : CreateEngineForCveda(notificationType),
                    ImportNotificationType.Cvedp => source == Constants.ChedSource.Traces
                        ? CreateEngineForTracesCvedp(notificationType)
                        : CreateEngineForCvedp(notificationType),
                    ImportNotificationType.Chedpp => source == Constants.ChedSource.Traces
                        ? CreateEngineForTracesChedpp(notificationType)
                        : CreateEngineForChedpp(notificationType),
                    ImportNotificationType.Ced => source == Constants.ChedSource.Traces
                        ? CreateEngineForTracesCed(notificationType)
                        : CreateEngineForCed(notificationType),
                    _ => new DecisionRulesEngine(
                        "Unknown",
                        "Unknown",
                        new List<IDecisionRule> { AddRule<UnknownChedTypeDecisionRule>() },
                        _logger,
                        _options
                    ),
                };
            }
        );
    }

    private DecisionRulesEngine CreateEngineForFis(string chedType)
    {
        var rules = new List<IDecisionRule> { AddRule<FisIuuCheckRule>() };

        return new DecisionRulesEngine(
            Constants.IuuSource.Fis,
            chedType,
            rules,
            serviceProvider.GetRequiredService<ILogger<DecisionRulesEngine>>(),
            _options
        );
    }

    private DecisionRulesEngine CreateEngineForTracesCveda(string chedType)
    {
        var rules = new List<IDecisionRule>
        {
            AddRule<TracesReservationDecisionRule>(),
            AddRule<TracesCommodityQuantityCheckDecisionRule>(),
            AddRule<TracesCommodityCodeDecisionRule>(),
            AddRule<TracesWrongChedTypeDecisionRule>(),
            AddRule<TracesTerminalStatusDecisionRule>(),
            AddRule<TracesCvedaDecisionRule>(),
        };

        return new DecisionRulesEngine(
            Constants.ChedSource.Traces,
            chedType,
            rules,
            serviceProvider.GetRequiredService<ILogger<DecisionRulesEngine>>(),
            _options
        );
    }

    private DecisionRulesEngine CreateEngineForTracesCvedp(string chedType)
    {
        var rules = new List<IDecisionRule>
        {
            AddRule<TracesReservationDecisionRule>(),
            AddRule<TracesCommodityQuantityCheckDecisionRule>(),
            AddRule<TracesCommodityCodeDecisionRule>(),
            AddRule<TracesWrongChedTypeDecisionRule>(),
            AddRule<TracesTerminalStatusDecisionRule>(),
            AddRule<TracesCvedpDecisionRule>(),
        };

        return new DecisionRulesEngine(
            Constants.ChedSource.Traces,
            chedType,
            rules,
            serviceProvider.GetRequiredService<ILogger<DecisionRulesEngine>>(),
            _options
        );
    }

    private DecisionRulesEngine CreateEngineForTracesChedpp(string chedType)
    {
        var rules = new List<IDecisionRule>
        {
            AddRule<TracesReservationDecisionRule>(),
            AddRule<TracesCommodityQuantityCheckDecisionRule>(),
            AddRule<TracesCommodityCodeDecisionRule>(),
            AddRule<TracesWrongChedTypeDecisionRule>(),
            AddRule<TracesTerminalStatusDecisionRule>(),
            AddRule<TracesChedppDecisionRule>(),
        };

        return new DecisionRulesEngine(
            Constants.ChedSource.Traces,
            chedType,
            rules,
            serviceProvider.GetRequiredService<ILogger<DecisionRulesEngine>>(),
            _options
        );
    }

    private DecisionRulesEngine CreateEngineForTracesCed(string chedType)
    {
        var rules = new List<IDecisionRule>
        {
            AddRule<TracesReservationDecisionRule>(),
            AddRule<TracesCommodityQuantityCheckDecisionRule>(),
            AddRule<TracesCommodityCodeDecisionRule>(),
            AddRule<TracesWrongChedTypeDecisionRule>(),
            AddRule<TracesTerminalStatusDecisionRule>(),
            AddRule<TracesCedDecisionRule>(),
        };

        return new DecisionRulesEngine(
            Constants.ChedSource.Traces,
            chedType,
            rules,
            serviceProvider.GetRequiredService<ILogger<DecisionRulesEngine>>(),
            _options
        );
    }

    private DecisionRulesEngine CreateEngineForCveda(string chedType)
    {
        var rules = new List<IDecisionRule>
        {
            AddRule<CommodityQuantityCheckDecisionRule>(),
            AddRule<CommodityCodeDecisionRule>(),
            AddRule<OrphanCheckCodeDecisionRule>(),
            AddRule<UnlinkedNotificationDecisionRule>(),
            AddRule<WrongChedTypeDecisionRule>(),
            AddRule<TerminalStatusDecisionRule>(),
            AddRule<AmendDecisionRule>(),
            AddRule<InspectionRequiredDecisionRule>(),
            AddRule<CvedaDecisionRule>(),
        };

        return new DecisionRulesEngine(
            Constants.ChedSource.Ipaffs,
            chedType,
            rules,
            serviceProvider.GetRequiredService<ILogger<DecisionRulesEngine>>(),
            _options
        );
    }

    private DecisionRulesEngine CreateEngineForCvedp(string chedType)
    {
        var rules = new List<IDecisionRule>
        {
            AddRule<CommodityQuantityCheckDecisionRule>(),
            AddRule<CommodityCodeDecisionRule>(),
            AddRule<OrphanCheckCodeDecisionRule>(),
            AddRule<UnlinkedNotificationDecisionRule>(),
            AddRule<WrongChedTypeDecisionRule>(),
            AddRule<TerminalStatusDecisionRule>(),
            AddRule<AmendDecisionRule>(),
            AddRule<InspectionRequiredDecisionRule>(),
            AddRule<CvedpIuuCheckRule>(),
            AddRule<CvedpDecisionRule>(),
        };

        return new DecisionRulesEngine(
            Constants.ChedSource.Ipaffs,
            chedType,
            rules,
            serviceProvider.GetRequiredService<ILogger<DecisionRulesEngine>>(),
            _options
        );
    }

    private DecisionRulesEngine CreateEngineForChedpp(string chedType)
    {
        var rules = new List<IDecisionRule>
        {
            AddRule<CommodityQuantityCheckDecisionRule>(),
            AddRule<CommodityCodeDecisionRule>(),
            AddRule<OrphanCheckCodeDecisionRule>(),
            AddRule<UnlinkedNotificationDecisionRule>(),
            AddRule<WrongChedTypeDecisionRule>(),
            AddRule<TerminalStatusDecisionRule>(),
            AddRule<AmendDecisionRule>(),
            AddRule<ChedppDecisionRule>(),
        };

        return new DecisionRulesEngine(
            Constants.ChedSource.Ipaffs,
            chedType,
            rules,
            serviceProvider.GetRequiredService<ILogger<DecisionRulesEngine>>(),
            _options
        );
    }

    private DecisionRulesEngine CreateEngineForCed(string chedType)
    {
        var rules = new List<IDecisionRule>
        {
            AddRule<CommodityQuantityCheckDecisionRule>(),
            AddRule<CommodityCodeDecisionRule>(),
            AddRule<OrphanCheckCodeDecisionRule>(),
            AddRule<UnlinkedNotificationDecisionRule>(),
            AddRule<WrongChedTypeDecisionRule>(),
            AddRule<TerminalStatusDecisionRule>(),
            AddRule<AmendDecisionRule>(),
            AddRule<InspectionRequiredDecisionRule>(),
            AddRule<CedDecisionRule>(),
        };

        return new DecisionRulesEngine(
            Constants.ChedSource.Ipaffs,
            chedType,
            rules,
            serviceProvider.GetRequiredService<ILogger<DecisionRulesEngine>>(),
            _options
        );
    }

    private T AddRule<T>()
        where T : notnull
    {
        return serviceProvider.GetRequiredService<T>();
    }
}
