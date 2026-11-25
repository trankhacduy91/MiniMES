using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MiniMes.Contracts.Erp;

// Spec M8 2.1: the interface contract between the ERP (MockErp) and the MES, shared by both programs so a change
// breaks the compile on both sides. docs/erp-interface.md is the human-readable version of this file.

// Every message on the wire is an envelope; the payload depends on MessageType.
// MessageId is made by the sender and never changes when the same message is sent again (rule I1).
public sealed record ErpEnvelope(
    Guid MessageId,
    string MessageType,
    int SchemaVersion,
    DateTime OccurredAtUtc,
    string Source,
    JsonElement Payload)
{
    public const int CurrentSchemaVersion = 1;

    public static ErpEnvelope Wrap<T>(T payload, string source, DateTime occurredAtUtc, Guid? messageId = null)
        where T : class
        => new(messageId ?? Guid.NewGuid(), ErpMessageTypes.Of<T>(), CurrentSchemaVersion,
            DateTime.SpecifyKind(occurredAtUtc, DateTimeKind.Utc), source,
            JsonSerializer.SerializeToElement(payload, ErpJson.Options));

    // A delivery from the broker: null + error when it is not an envelope at all (bad JSON, no id, no type).
    // Such a message cannot even be logged by id, let alone answered: the receiver dead-letters it.
    public static ErpEnvelope? TryParse(ReadOnlySpan<byte> body, out string? error)
    {
        try
        {
            var e = JsonSerializer.Deserialize<ErpEnvelope>(body, ErpJson.Options);
            error = e is null || e.MessageId == Guid.Empty || string.IsNullOrWhiteSpace(e.MessageType)
                || e.Payload.ValueKind != JsonValueKind.Object
                ? "Not an ERP envelope (messageId, messageType and payload are required)." : null;
            return error is null ? e : null;
        }
        catch (JsonException ex)
        {
            error = ex.Message;
            return null;
        }
    }

    // Throws when the envelope carries another message type: reading a confirmation as an order is a bug, not data.
    public T ReadPayload<T>() where T : class
    {
        var expected = ErpMessageTypes.Of<T>();
        if (MessageType != expected)
            throw new InvalidOperationException($"Envelope {MessageId} is {MessageType}, not {expected}.");
        return Payload.Deserialize<T>(ErpJson.Options)
            ?? throw new JsonException($"Envelope {MessageId} has an empty payload.");
    }
}

// ---------- ERP -> MES ----------

// Qty is decimal because ERPs send decimals; the MES accepts whole numbers only (one serial per unit, rule I4).
public sealed record ProductionOrderReleased(
    string ErpOrderNo,
    string ItemCode,
    decimal Qty,
    string Uom,
    string LineCode,              // the MES Line.Code, agreed in the interface spec (no mapping table, spec M8 4)
    DateTime PlannedStartUtc,
    DateTime PlannedEndUtc,
    int Priority);

public sealed record ProductionOrderCancelled(string ErpOrderNo, string Reason);

// The ERP's answer to a MES message: was it booked (Accepted) or refused, and why (rule I12).
public sealed record ErpAck(Guid OriginalMessageId, string Result, string? Code, string? Text);

// ---------- MES -> ERP ----------

public sealed record ProductionConfirmation(
    string ErpOrderNo,
    string WoNo,
    int YieldQty,
    int ScrapQty,
    bool Final,
    DateTime ConfirmedAtUtc);

public sealed record GoodsIssue(string ErpOrderNo, string WoNo, IReadOnlyList<GoodsIssueLine> Lines);

public sealed record GoodsIssueLine(string ItemCode, string LotNo, decimal Qty, string Uom);

// ---------- names ----------

public static class ErpMessageTypes
{
    public const string ProductionOrderReleased = nameof(Erp.ProductionOrderReleased);
    public const string ProductionOrderCancelled = nameof(Erp.ProductionOrderCancelled);
    public const string ProductionConfirmation = nameof(Erp.ProductionConfirmation);
    public const string GoodsIssue = nameof(Erp.GoodsIssue);
    public const string ErpAck = nameof(Erp.ErpAck);

    private static readonly Dictionary<Type, string> ByType = new()
    {
        [typeof(ProductionOrderReleased)] = ProductionOrderReleased,
        [typeof(ProductionOrderCancelled)] = ProductionOrderCancelled,
        [typeof(ProductionConfirmation)] = ProductionConfirmation,
        [typeof(GoodsIssue)] = GoodsIssue,
        [typeof(ErpAck)] = ErpAck,
    };

    public static IReadOnlyCollection<string> All => ByType.Values;

    public static string Of<T>() => ByType.TryGetValue(typeof(T), out var name)
        ? name
        : throw new ArgumentException($"{typeof(T).Name} is not an ERP interface message.");
}

public static class ErpSources
{
    public const string Erp = "MockErp";
    public const string Mes = "MiniMes";
}

public static class ErpAckResults
{
    public const string Accepted = "Accepted";
    public const string Rejected = "Rejected";
}

// Spec M8 bước 1: one code per reason, in ErpAck.Code and in InboxMessage.ErrorCode (docs/erp-interface.md).
public static class ErpErrorCodes
{
    // MES refuses an order (rule I4, I3, I7)
    public const string InvalidOrderNo = "INVALID_ORDER_NO";
    public const string ItemNotFound = "ITEM_NOT_FOUND";
    public const string ItemInactive = "ITEM_INACTIVE";
    public const string ItemNotProducible = "ITEM_NOT_PRODUCIBLE";   // raw material: bought, never made
    public const string NoApprovedBom = "NO_APPROVED_BOM";
    public const string NoApprovedRouting = "NO_APPROVED_ROUTING";
    public const string UomMismatch = "UOM_MISMATCH";
    public const string LineNotFound = "LINE_NOT_FOUND";
    public const string InvalidQty = "INVALID_QTY";
    public const string InvalidDates = "INVALID_DATES";
    public const string OrderAlreadyExists = "ORDER_ALREADY_EXISTS";
    public const string OrderNotFound = "ORDER_NOT_FOUND";
    public const string CannotCancel = "CANNOT_CANCEL";

    // ERP refuses a confirmation or goods issue
    public const string PeriodClosed = "PERIOD_CLOSED";
}

// Spec M8 2.1: exchanges, routing keys and queues. Both programs declare all of it at start-up (idempotent), so a
// message sent before the other side has ever run still has a queue to wait in: an exchange with no bound queue
// drops what it receives. Both must declare each queue with the same arguments, or RabbitMQ refuses the second
// declaration (PRECONDITION_FAILED): the arguments live here, in one place.
public static class ErpTopology
{
    public const string ErpExchange = "erp.out";           // MockErp publishes here
    public const string MesExchange = "mes.out";           // MES publishes here
    public const string DeadLetterExchange = "dlx";

    public const string OrderRoutingKey = "order";         // ProductionOrderReleased / Cancelled
    public const string AckRoutingKey = "ack";             // ErpAck from the ERP
    public const string ErpRoutingKey = "erp";             // everything the MES sends

    public const string MesInboundQueue = "mes.erp-in";
    public const string MesInboundDeadLetterQueue = "mes.erp-in.dlq";
    public const string MesAckQueue = "mes.erp-ack";
    public const string ErpInboundQueue = "erp.mes-in";

    // Arguments of mes.erp-in: a message nacked without requeue goes to dlx -> mes.erp-in.dlq.
    public static IDictionary<string, object?> MesInboundQueueArguments() => new Dictionary<string, object?>
    {
        ["x-dead-letter-exchange"] = DeadLetterExchange,
        ["x-dead-letter-routing-key"] = MesInboundQueue,
    };

    // Every queue of the interface, with its exchange, routing key and arguments (null = none).
    public static IReadOnlyList<(string Queue, string Exchange, string RoutingKey, IDictionary<string, object?>? Arguments)> Bindings =>
    [
        (MesInboundQueue, ErpExchange, OrderRoutingKey, MesInboundQueueArguments()),
        (MesAckQueue, ErpExchange, AckRoutingKey, null),
        (ErpInboundQueue, MesExchange, ErpRoutingKey, null),
        (MesInboundDeadLetterQueue, DeadLetterExchange, MesInboundQueue, null),
    ];

    public static IReadOnlyList<string> Exchanges => [ErpExchange, MesExchange, DeadLetterExchange];
}

public static class ErpJson
{
    // Same style as the MQTT contract (MachineJson): camelCase, case-insensitive reading, UTC written with "Z".
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new UtcDateTimeConverter() },
    };

    // Reading accepts any offset and normalises to UTC (Kind = Utc); a value without offset is taken as UTC.
    private sealed class UtcDateTimeConverter : JsonConverter<DateTime>
    {
        public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var s = reader.GetString() ?? throw new JsonException("A timestamp is null.");
            return DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).UtcDateTime;
        }

        public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options)
        {
            var utc = value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc);
            writer.WriteStringValue(utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
        }
    }
}
