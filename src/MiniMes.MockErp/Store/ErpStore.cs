using System.Globalization;
using Microsoft.Data.Sqlite;

namespace MiniMes.MockErp.Store;

public static class OrderStatus
{
    public const string Released = "Released";
    public const string Cancelled = "Cancelled";
    public const string Confirmed = "Confirmed";
    public const string RejectedByMes = "RejectedByMes";
}

public sealed record ErpOrder(string OrderNo, string ItemCode, decimal Qty, string Uom, string LineCode,
    DateTime PlannedStartUtc, DateTime PlannedEndUtc, int Priority, string Status,
    int? YieldQty, int? ScrapQty, string? MesNote);

public sealed record OutMessage(Guid MessageId, string OrderNo, string MessageType, string EnvelopeJson, DateTime CreatedAt, DateTime? SentAt);

public sealed record StockRow(string ItemCode, string LotNo, decimal Qty);

// Spec M8 2.5: the mock ERP's books in one SQLite file, so a restart forgets nothing (above all which messages it
// has already booked: without that, a redelivery after a restart would book a confirmation twice).
// Every change goes through a session = one connection + one transaction.
public sealed class ErpStore(string connectionString)
{
    public const long FirstOrderNo = 1000001;

    public static ErpStore ForFile(string path)
        => new(new SqliteConnectionStringBuilder { DataSource = path, DefaultTimeout = 5, Pooling = false }.ToString());

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var c = new SqliteConnection(connectionString);
        await c.OpenAsync(ct);
        // WAL: the console and the consumer may write at the same time; readers never block the writer.
        await Exec(c, null, "PRAGMA journal_mode = WAL;", ct);
        await Exec(c, null, """
            CREATE TABLE IF NOT EXISTS Orders (
                OrderNo TEXT PRIMARY KEY, ItemCode TEXT NOT NULL, Qty TEXT NOT NULL, Uom TEXT NOT NULL,
                LineCode TEXT NOT NULL, PlannedStartUtc TEXT NOT NULL, PlannedEndUtc TEXT NOT NULL, Priority INTEGER NOT NULL,
                Status TEXT NOT NULL, YieldQty INTEGER NULL, ScrapQty INTEGER NULL, MesNote TEXT NULL);
            CREATE TABLE IF NOT EXISTS OutMessages (
                MessageId TEXT PRIMARY KEY, OrderNo TEXT NOT NULL, MessageType TEXT NOT NULL, EnvelopeJson TEXT NOT NULL,
                CreatedAt TEXT NOT NULL, SentAt TEXT NULL);
            CREATE INDEX IF NOT EXISTS IX_OutMessages_Order ON OutMessages (OrderNo, CreatedAt);
            CREATE TABLE IF NOT EXISTS ProcessedMessages (
                MessageId TEXT PRIMARY KEY, MessageType TEXT NOT NULL, ProcessedAt TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS Stock (
                ItemCode TEXT NOT NULL, LotNo TEXT NOT NULL, Qty TEXT NOT NULL, PRIMARY KEY (ItemCode, LotNo));
            CREATE TABLE IF NOT EXISTS Settings (Key TEXT PRIMARY KEY, Value TEXT NOT NULL);
            """, ct);
    }

    public async Task<ErpSession> BeginAsync(CancellationToken ct = default)
    {
        var c = new SqliteConnection(connectionString);
        await c.OpenAsync(ct);
        // IMMEDIATE: take the write lock at the start, so two sessions never both read "not processed yet".
        // (Only the synchronous overload takes "deferred"; it is a local file, there is no network wait to free.)
        var tx = c.BeginTransaction(deferred: false);
        return new ErpSession(c, tx);
    }

    internal static async Task Exec(SqliteConnection c, SqliteTransaction? tx, string sql, CancellationToken ct, params (string, object?)[] args)
    {
        await using var cmd = Command(c, tx, sql, args);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    internal static SqliteCommand Command(SqliteConnection c, SqliteTransaction? tx, string sql, (string, object?)[] args)
    {
        var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }
}

// Decimals and dates are stored as invariant text: SQLite has no decimal type, and REAL would turn 12.5 g of
// solder paste into 12.4999999.
public sealed class ErpSession(SqliteConnection connection, SqliteTransaction tx) : IAsyncDisposable
{
    private static string D(decimal v) => v.ToString(CultureInfo.InvariantCulture);
    private static decimal D(string s) => decimal.Parse(s, CultureInfo.InvariantCulture);
    private static string T(DateTime v) => v.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static DateTime T(string s) => DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    private Task Exec(string sql, CancellationToken ct, params (string, object?)[] args) => ErpStore.Exec(connection, tx, sql, ct, args);

    private async Task<object?> Scalar(string sql, CancellationToken ct, params (string, object?)[] args)
    {
        await using var cmd = ErpStore.Command(connection, tx, sql, args);
        return await cmd.ExecuteScalarAsync(ct);
    }

    private async Task<List<T>> Query<T>(string sql, Func<SqliteDataReader, T> map, CancellationToken ct, params (string, object?)[] args)
    {
        await using var cmd = ErpStore.Command(connection, tx, sql, args);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<T>();
        while (await r.ReadAsync(ct)) rows.Add(map(r));
        return rows;
    }

    // ---------- settings ----------

    public async Task<string> NextOrderNoAsync(CancellationToken ct)
    {
        var current = await Scalar("SELECT Value FROM Settings WHERE Key = 'NextOrderNo'", ct) as string;
        var next = current is null ? ErpStore.FirstOrderNo : long.Parse(current, CultureInfo.InvariantCulture);
        await Exec("INSERT INTO Settings (Key, Value) VALUES ('NextOrderNo', $v) ON CONFLICT(Key) DO UPDATE SET Value = $v", ct,
            ("$v", (next + 1).ToString(CultureInfo.InvariantCulture)));
        return next.ToString(CultureInfo.InvariantCulture);
    }

    public async Task<bool> IsPeriodOpenAsync(CancellationToken ct)
        => await Scalar("SELECT Value FROM Settings WHERE Key = 'PeriodOpen'", ct) as string != "false";

    public Task SetPeriodOpenAsync(bool open, CancellationToken ct)
        => Exec("INSERT INTO Settings (Key, Value) VALUES ('PeriodOpen', $v) ON CONFLICT(Key) DO UPDATE SET Value = $v", ct,
            ("$v", open ? "true" : "false"));

    // ---------- orders ----------

    public Task AddOrderAsync(ErpOrder o, CancellationToken ct) => Exec("""
        INSERT INTO Orders (OrderNo, ItemCode, Qty, Uom, LineCode, PlannedStartUtc, PlannedEndUtc, Priority, Status)
        VALUES ($no, $item, $qty, $uom, $line, $start, $end, $prio, $status)
        """, ct, ("$no", o.OrderNo), ("$item", o.ItemCode), ("$qty", D(o.Qty)), ("$uom", o.Uom), ("$line", o.LineCode),
        ("$start", T(o.PlannedStartUtc)), ("$end", T(o.PlannedEndUtc)), ("$prio", o.Priority), ("$status", o.Status));

    public async Task<ErpOrder?> GetOrderAsync(string orderNo, CancellationToken ct)
        => (await Query("SELECT * FROM Orders WHERE OrderNo = $no", ReadOrder, ct, ("$no", orderNo))).SingleOrDefault();

    public Task<List<ErpOrder>> OrdersAsync(CancellationToken ct) => Query("SELECT * FROM Orders ORDER BY OrderNo", ReadOrder, ct);

    public Task SetOrderStatusAsync(string orderNo, string status, CancellationToken ct)
        => Exec("UPDATE Orders SET Status = $s WHERE OrderNo = $no", ct, ("$s", status), ("$no", orderNo));

    // status null = keep the status, only note what the MES said.
    public Task SetMesNoteAsync(string orderNo, string note, string? status, CancellationToken ct)
        => Exec("UPDATE Orders SET MesNote = $n, Status = COALESCE($s, Status) WHERE OrderNo = $no", ct,
            ("$n", note), ("$s", status), ("$no", orderNo));

    public Task ConfirmOrderAsync(string orderNo, int yieldQty, int scrapQty, CancellationToken ct)
        => Exec("UPDATE Orders SET Status = $s, YieldQty = $y, ScrapQty = $sc WHERE OrderNo = $no", ct,
            ("$s", OrderStatus.Confirmed), ("$y", yieldQty), ("$sc", scrapQty), ("$no", orderNo));

    private static ErpOrder ReadOrder(SqliteDataReader r) => new(
        r.GetString(r.GetOrdinal("OrderNo")), r.GetString(r.GetOrdinal("ItemCode")), D(r.GetString(r.GetOrdinal("Qty"))),
        r.GetString(r.GetOrdinal("Uom")), r.GetString(r.GetOrdinal("LineCode")),
        T(r.GetString(r.GetOrdinal("PlannedStartUtc"))), T(r.GetString(r.GetOrdinal("PlannedEndUtc"))),
        r.GetInt32(r.GetOrdinal("Priority")), r.GetString(r.GetOrdinal("Status")),
        r.IsDBNull(r.GetOrdinal("YieldQty")) ? null : r.GetInt32(r.GetOrdinal("YieldQty")),
        r.IsDBNull(r.GetOrdinal("ScrapQty")) ? null : r.GetInt32(r.GetOrdinal("ScrapQty")),
        r.IsDBNull(r.GetOrdinal("MesNote")) ? null : r.GetString(r.GetOrdinal("MesNote")));

    // ---------- messages sent to the MES (kept for "resend") ----------

    public Task AddOutMessageAsync(OutMessage m, CancellationToken ct) => Exec("""
        INSERT INTO OutMessages (MessageId, OrderNo, MessageType, EnvelopeJson, CreatedAt) VALUES ($id, $no, $type, $json, $at)
        """, ct, ("$id", m.MessageId.ToString()), ("$no", m.OrderNo), ("$type", m.MessageType), ("$json", m.EnvelopeJson), ("$at", T(m.CreatedAt)));

    public Task MarkOutMessageSentAsync(Guid id, DateTime at, CancellationToken ct)
        => Exec("UPDATE OutMessages SET SentAt = $at WHERE MessageId = $id", ct, ("$at", T(at)), ("$id", id.ToString()));

    public async Task<OutMessage?> LastOutMessageAsync(string orderNo, string? messageType, CancellationToken ct)
        => (await Query("""
            SELECT * FROM OutMessages WHERE OrderNo = $no AND ($type IS NULL OR MessageType = $type)
            ORDER BY CreatedAt DESC, rowid DESC LIMIT 1
            """, ReadOut, ct, ("$no", orderNo), ("$type", messageType))).SingleOrDefault();

    public async Task<OutMessage?> GetOutMessageAsync(Guid id, CancellationToken ct)
        => (await Query("SELECT * FROM OutMessages WHERE MessageId = $id", ReadOut, ct, ("$id", id.ToString()))).SingleOrDefault();

    private static OutMessage ReadOut(SqliteDataReader r) => new(
        Guid.Parse(r.GetString(r.GetOrdinal("MessageId"))), r.GetString(r.GetOrdinal("OrderNo")), r.GetString(r.GetOrdinal("MessageType")),
        r.GetString(r.GetOrdinal("EnvelopeJson")), T(r.GetString(r.GetOrdinal("CreatedAt"))),
        r.IsDBNull(r.GetOrdinal("SentAt")) ? null : T(r.GetString(r.GetOrdinal("SentAt"))));

    // ---------- messages received from the MES ----------

    public async Task<bool> IsProcessedAsync(Guid id, CancellationToken ct)
        => await Scalar("SELECT 1 FROM ProcessedMessages WHERE MessageId = $id", ct, ("$id", id.ToString())) is not null;

    public Task RecordProcessedAsync(Guid id, string type, DateTime at, CancellationToken ct)
        => Exec("INSERT INTO ProcessedMessages (MessageId, MessageType, ProcessedAt) VALUES ($id, $type, $at)", ct,
            ("$id", id.ToString()), ("$type", type), ("$at", T(at)));

    // ---------- stock ----------

    // Read-add-write is safe here: the session's IMMEDIATE transaction holds the write lock, nobody writes in between.
    // Stock may go negative: the mock never receives the material, only its consumption (a real ERP would refuse).
    public async Task AddStockAsync(string itemCode, string lotNo, decimal delta, CancellationToken ct)
    {
        var current = await Scalar("SELECT Qty FROM Stock WHERE ItemCode = $item AND LotNo = $lot", ct,
            ("$item", itemCode), ("$lot", lotNo)) as string;
        var qty = (current is null ? 0m : D(current)) + delta;
        await Exec("""
            INSERT INTO Stock (ItemCode, LotNo, Qty) VALUES ($item, $lot, $q)
            ON CONFLICT(ItemCode, LotNo) DO UPDATE SET Qty = $q
            """, ct, ("$item", itemCode), ("$lot", lotNo), ("$q", D(qty)));
    }

    public Task<List<StockRow>> StockAsync(CancellationToken ct)
        => Query("SELECT ItemCode, LotNo, Qty FROM Stock ORDER BY ItemCode, LotNo",
            r => new StockRow(r.GetString(0), r.GetString(1), D(r.GetString(2))), ct);

    public Task CommitAsync(CancellationToken ct) => tx.CommitAsync(ct);

    public async ValueTask DisposeAsync()
    {
        await tx.DisposeAsync();
        await connection.DisposeAsync();
    }
}
