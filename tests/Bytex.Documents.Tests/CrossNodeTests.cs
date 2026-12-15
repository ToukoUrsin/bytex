using Bytex.Backtest;
using Bytex.Core.Model;
using Bytex.Core.Model.Data;
using Bytex.Core.Model.Identifiers;
using Bytex.Core.Model.Instruments;
using Bytex.Core.Model.Primitives;
using Bytex.Documents.Runtime;
using Bytex.Documents.Schema;
using Bytex.Documents.Validation;

namespace Bytex.Documents.Tests;

// Why: "crossing up" is documented as the value going from at or below the reference to above it. A value that comes
// down to touch the reference and leaves it upwards has done exactly that, and a strategy that buys a pullback to its
// average is waiting for that bar.
public sealed class CrossNodeTests
{
    private const string Nodes = """
        { "id": "level", "type": "level.pinned", "params": { "price": "100" } },
        { "id": "up", "type": "cond.cross", "params": { "direction": "above" } },
        { "id": "down", "type": "cond.cross", "params": { "direction": "below" } },
        { "id": "buy", "type": "act.order", "params": { "side": "buy", "orderType": "market", "sizing": { "mode": "fixed", "value": "0.01" } } }
        """;

    private const string Edges = """
        { "from": "bars:close", "to": "up:value" }, { "from": "level:price", "to": "up:reference" },
        { "from": "bars:close", "to": "down:value" }, { "from": "level:price", "to": "down:reference" },
        { "from": "up:out", "to": "buy:trigger" }
        """;

    private static readonly UnixNanos _start = UnixNanos.FromDateTimeOffset(new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero));

    private const long Minute = 60_000_000_000L;

    private static Bar Bar(int minute, decimal open, decimal high, decimal low, decimal close, decimal volume = 10m)
    {
        Instrument instrument = Fixtures.BtcUsdt();
        UnixNanos ts = _start.AddNanos((minute + 1) * Minute);
        return new Bar(Fixtures.MinuteBars(instrument), instrument.MakePrice(open), instrument.MakePrice(high), instrument.MakePrice(low), instrument.MakePrice(close),
            instrument.MakeQuantity(volume), ts, ts);
    }

    private static Bar Flat(int minute, decimal price, decimal volume = 10m) => Bar(minute, price, price, price, price, volume);

    /// <summary>The document runs over exactly the bars given, so every number a test expects can be worked out by hand.</summary>
    private static (BacktestResult Result, DocumentStrategy Strategy) Run(string nodes, string edges, IEnumerable<Bar> bars)
    {
        StrategyDocument document = DocumentJson.Deserialize("""
            {
              "schemaVersion": "2.0",
              "id": "cross",
              "name": "cross",
              "instruments": [ { "ref": "primary", "marketKey": "bx-market:v2/SIM/BTCUSDT" } ],
              "candleSeriesDefinitions": [ { "ref": "main", "instrument": "primary", "step": 1, "aggregation": "minute", "priceType": "last", "source": "provider" } ],
              "nodes": [ { "id": "bars", "type": "data.bars", "params": { "candleSeries": "main" } }, NODES ],
              "edges": [ EDGES ],
              "repeat": { "enabled": true }
            }
            """.Replace("NODES", nodes, StringComparison.Ordinal).Replace("EDGES", edges, StringComparison.Ordinal));
        ValidationReport report = new DocumentValidator().Validate(document);
        Assert.True(report.IsValid, string.Join("; ", report.Blocks.Select(b => b.ToString())));

        Instrument instrument = Fixtures.BtcUsdt();
        using BacktestEngine engine = new(new BacktestEngineConfig { RunId = "cross" });
        engine.AddInstrument(instrument);
        engine.AddVenue(new SimulatedVenueConfig
        {
            Venue = Fixtures.Sim,
            AccountType = AccountType.Cash,
            StartingBalances = [new Money(1_000_000m, Currencies.USDT), new Money(10m, Currencies.BTC)],
        });
        engine.AddData(bars.Cast<IData>());
        DocumentStrategy strategy = new(new DocumentStrategyConfig { Document = document, StrategyId = new StrategyId("Doc-001") });
        engine.AddStrategy(strategy);
        engine.Run();
        return (engine.GetResult(), strategy);
    }

    private static DocumentStrategy Closes(params decimal[] closes) => Run(Nodes, Edges, closes.Select((c, i) => Flat(i, c))).Strategy;

    [Fact]
    public void A_value_that_leaves_the_reference_upwards_after_touching_it_crosses_up()
    {
        // 102 above, 100 at the reference, 101 above: the last bar goes from at the reference to above it.
        Assert.True((bool)Closes(102m, 100m, 101m).LastValues["up:out"]!);

        // The same from below, which already fired, still fires once.
        Assert.True((bool)Closes(99m, 100m, 101m).LastValues["up:out"]!);
    }

    [Fact]
    public void A_value_that_leaves_the_reference_downwards_after_touching_it_crosses_down()
    {
        Assert.True((bool)Closes(98m, 100m, 99m).LastValues["down:out"]!);
    }

    [Fact]
    public void A_value_that_starts_on_the_reference_and_rises_crosses_up()
    {
        Assert.True((bool)Closes(100m, 101m).LastValues["up:out"]!);
    }

    [Fact]
    public void A_value_that_only_touches_the_reference_does_not_cross()
    {
        DocumentStrategy touch = Closes(102m, 100m);
        Assert.False((bool)touch.LastValues["up:out"]!);
        Assert.False((bool)touch.LastValues["down:out"]!);
    }
}
