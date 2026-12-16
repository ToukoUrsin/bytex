using Bytex.Backtest;
using Bytex.Core.Caching;
using Bytex.Core.Model;
using Bytex.Core.Model.Data;
using Bytex.Core.Model.Identifiers;
using Bytex.Core.Model.Instruments;
using Bytex.Core.Model.Orders;
using Bytex.Core.Model.Primitives;
using Bytex.Documents.Runtime;
using Bytex.Documents.Schema;
using Bytex.Documents.Validation;
using Xunit;

namespace Bytex.Documents.Tests;

// Why: docs/concepts/documents.md - "An action node owns the orders it places. It tags them with its own id". Every
// other action node writes node:<id> on what it sends; a bracket is three orders, and all three are the node's.
public sealed class BracketNodeOwnershipTests
{
    private const string BuyBracket = """
        {
          "schemaVersion": "2.0",
          "id": "bracket-owns-its-orders",
          "name": "A bracket on the first cross",
          "instruments": [ { "ref": "primary", "marketKey": "bx-market:v2/SIM/BTCUSDT" } ],
          "candleSeriesDefinitions": [ { "ref": "main", "instrument": "primary", "step": 1, "aggregation": "minute", "priceType": "last", "source": "provider" } ],
          "nodes": [
            { "id": "bars", "type": "data.bars", "params": { "candleSeries": "main" } },
            { "id": "fast", "type": "ind.ema", "params": { "period": 10 } },
            { "id": "slow", "type": "ind.ema", "params": { "period": 30 } },
            { "id": "cross", "type": "cond.cross", "params": { "direction": "above" } },
            { "id": "stopAt", "type": "level.pinned", "params": { "price": 100 } },
            { "id": "targetAt", "type": "level.pinned", "params": { "price": 10000000 } },
            { "id": "enter", "type": "act.bracket", "params": { "side": "buy", "sizing": { "mode": "fixed", "value": 0.05 }, "onlyWhenFlat": true } }
          ],
          "edges": [
            { "from": "bars:bars", "to": "fast:bars" },
            { "from": "bars:bars", "to": "slow:bars" },
            { "from": "fast:value", "to": "cross:value" },
            { "from": "slow:value", "to": "cross:reference" },
            { "from": "cross:out", "to": "enter:trigger" },
            { "from": "stopAt:price", "to": "enter:stop" },
            { "from": "targetAt:price", "to": "enter:target" }
          ],
          "repeat": { "enabled": true }
        }
        """;

    [Fact]
    public void Every_order_of_a_bracket_carries_the_id_of_the_node_that_placed_it()
    {
        StrategyDocument document = DocumentJson.Deserialize(BuyBracket);
        ValidationReport report = new DocumentValidator().Validate(document);
        Assert.True(report.IsValid, string.Join("; ", report.Findings.Select(f => f.Code + " " + f.Message)));

        Instrument instrument = Fixtures.BtcUsdt();
        CandleSeries candleSeries = Fixtures.MinuteBars(instrument);
        using BacktestEngine engine = new(new BacktestEngineConfig { RunId = "bracket-owner" });
        engine.AddInstrument(instrument);
        engine.AddVenue(new SimulatedVenueConfig
        {
            Venue = Fixtures.Sim,
            AccountType = AccountType.Cash,
            StartingBalances = [new Money(1_000_000m, Currencies.USDT)],
        });
        engine.AddData(Fixtures.RandomWalkBars(instrument, candleSeries, 300).Cast<IData>());
        DocumentStrategy strategy = new(new DocumentStrategyConfig { Document = document, StrategyId = new StrategyId("Doc-001") });
        engine.AddStrategy(strategy);
        engine.Run();
        ICache cache = engine.TradingRuntime.Cache;

        IReadOnlyList<Order> orders = cache.Orders(marketKey: instrument.Id);
        Assert.Contains(orders, o => o.Type == OrderType.Market);       // the entry
        Assert.Contains(orders, o => o.Type == OrderType.StopMarket);   // the stop-loss
        Assert.Contains(orders, o => o.Type == OrderType.Limit);        // the take-profit
        Assert.All(orders, o => Assert.Contains("node:enter", o.Tags));
    }
}
