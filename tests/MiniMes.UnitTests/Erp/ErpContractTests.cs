using System.Text.Json;
using MiniMes.Contracts.Erp;

namespace MiniMes.UnitTests.Erp;

// Spec M8 step 1: the ERP interface contract (envelope + 5 payloads) survives a trip over the wire unchanged.
public class ErpContractTests
{
    private static readonly DateTime At = new(2026, 11, 25, 0, 31, 12, 345, DateTimeKind.Utc);
    private static readonly Guid Id = Guid.Parse("7d1e5c1a-0000-4000-8000-000000000123");

    private static ErpEnvelope OverTheWire(ErpEnvelope e)
        => JsonSerializer.Deserialize<ErpEnvelope>(JsonSerializer.Serialize(e, ErpJson.Options), ErpJson.Options)!;

    public static TheoryData<object> Payloads => new()
    {
        new ProductionOrderReleased("1000123", "PCB-A", 200m, "PCS", "L1", At, At.AddHours(8), 3),
        new ProductionOrderCancelled("1000123", "Customer order withdrawn"),
        new ProductionConfirmation("1000123", "WO-2611-00061", 197, 3, true, At),
        new GoodsIssue("1000123", "WO-2611-00061",
        [
            new GoodsIssueLine("RES-10K", "L261103000001", 400m, "PCS"),
            new GoodsIssueLine("SOLDER-PASTE", "L261103000007", 12.5m, "G"),
        ]),
        new ErpAck(Id, ErpAckResults.Rejected, ErpErrorCodes.PeriodClosed, "Posting period 2026/10 is closed."),
    };

    [Theory]
    [MemberData(nameof(Payloads))]
    public void Every_payload_round_trips_inside_an_envelope(object payload)
    {
        var (envelope, back) = payload switch
        {
            ProductionOrderReleased p => RoundTrip(p),
            ProductionOrderCancelled p => RoundTrip(p),
            ProductionConfirmation p => RoundTrip(p),
            GoodsIssue p => RoundTrip(p),
            ErpAck p => RoundTrip(p),
            _ => throw new ArgumentException(payload.GetType().Name),
        };

        Assert.Equal(Id, envelope.MessageId);
        Assert.Equal(payload.GetType().Name, envelope.MessageType);
        Assert.Equal(ErpEnvelope.CurrentSchemaVersion, envelope.SchemaVersion);
        Assert.Equal(At, envelope.OccurredAtUtc);
        Assert.Equal(DateTimeKind.Utc, envelope.OccurredAtUtc.Kind);
        // records compare by value, but GoodsIssue holds a list: compare its JSON instead
        Assert.Equal(JsonSerializer.Serialize(payload, ErpJson.Options), JsonSerializer.Serialize(back, ErpJson.Options));
    }

    private static (ErpEnvelope, object) RoundTrip<T>(T payload) where T : class
    {
        var received = OverTheWire(ErpEnvelope.Wrap(payload, ErpSources.Erp, At, Id));
        return (received, received.ReadPayload<T>());
    }

    [Fact]
    public void Json_is_camel_case_with_utc_z_timestamps()
    {
        var order = new ProductionOrderReleased("1000123", "PCB-A", 200m, "PCS", "L1", At, At.AddHours(8), 3);

        var json = JsonSerializer.Serialize(ErpEnvelope.Wrap(order, ErpSources.Erp, At, Id), ErpJson.Options);

        Assert.Contains("\"messageId\":\"7d1e5c1a-0000-4000-8000-000000000123\"", json);
        Assert.Contains("\"messageType\":\"ProductionOrderReleased\"", json);
        Assert.Contains("\"occurredAtUtc\":\"2026-11-25T00:31:12.345Z\"", json);   // "Z", not "+00:00"
        Assert.Contains("\"erpOrderNo\":\"1000123\"", json);
        Assert.Contains("\"plannedEndUtc\":\"2026-11-25T08:31:12.345Z\"", json);
    }

    [Fact]
    public void Timestamps_with_an_offset_are_read_as_utc()
    {
        // An ERP in Vietnam may send local time with its offset; the MES stores UTC only.
        const string json = """
            {"messageId":"7d1e5c1a-0000-4000-8000-000000000123","messageType":"ProductionOrderCancelled",
             "schemaVersion":1,"occurredAtUtc":"2026-11-25T07:31:12.345+07:00","source":"MockErp",
             "payload":{"erpOrderNo":"1000123","reason":"x"}}
            """;

        var e = JsonSerializer.Deserialize<ErpEnvelope>(json, ErpJson.Options)!;

        Assert.Equal(At, e.OccurredAtUtc);
        Assert.Equal(DateTimeKind.Utc, e.OccurredAtUtc.Kind);
    }

    [Fact]
    public void Reading_the_payload_as_another_message_type_throws()
    {
        var e = ErpEnvelope.Wrap(new ProductionOrderCancelled("1000123", "x"), ErpSources.Erp, At);

        var ex = Assert.Throws<InvalidOperationException>(() => e.ReadPayload<ProductionOrderReleased>());
        Assert.Contains("ProductionOrderCancelled", ex.Message);
    }

    [Fact]
    public void Wrap_makes_a_new_message_id_unless_one_is_given()
    {
        var p = new ProductionOrderCancelled("1000123", "x");

        Assert.NotEqual(ErpEnvelope.Wrap(p, ErpSources.Erp, At).MessageId, ErpEnvelope.Wrap(p, ErpSources.Erp, At).MessageId);
        Assert.Equal(Id, ErpEnvelope.Wrap(p, ErpSources.Erp, At, Id).MessageId);   // resend keeps the id (rule I1)
    }

    [Fact]
    public void Only_interface_records_have_a_message_type()
    {
        Assert.Equal(5, ErpMessageTypes.All.Count);
        Assert.Throws<ArgumentException>(() => ErpMessageTypes.Of<GoodsIssueLine>());
    }
}
