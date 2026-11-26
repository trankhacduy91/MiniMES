# Module 8 — ERP Integration: lệnh sản xuất xuống, xác nhận sản lượng và tiêu hao lên

> Module này nối MES với ERP (giả lập bằng `MockErp`). Chiều xuống, ERP gửi **production order**, MES tạo WO Draft. Chiều lên, khi WO Completed, MES gửi **production confirmation** (sản lượng đạt, phế phẩm) và **goods issue** (vật tư đã tiêu hao theo lot). Mọi message đi qua RabbitMQ. MES đảm bảo không mất, không trùng và không "nửa vời" bằng **Inbox / Transactional Outbox**. Lỗi interface hiện trên màn hình **Interface Monitor** để IT MES xử lý.
> Sau khi xong bạn có: project `MiniMes.MockErp` (console, SQLite); bảng `InboxMessage`, `OutboxMessage`; consumer nhận lệnh từ ERP; outbox dispatcher có retry, backoff, publisher confirm; xử lý ACK/từ chối nghiệp vụ từ ERP; Interface Monitor (API + WPF); integration test bằng Testcontainers RabbitMQ chứng minh "tắt broker giữa chừng vẫn gửi đúng 1 lần".
> Thời lượng ước tính: ~20 giờ (khoảng 11 buổi 1,5–2 giờ).
> Module tiên quyết: M0 (audit, Testcontainers, Docker Compose), M1 (`Item.Uom`, `Line`), M2 (`WorkOrder`, `ExternalRef`, state machine), M3 (`ScanExecutor` gọi `TryAutoComplete`), M6 (`SerialComponent`: lot nào đã dùng bao nhiêu). Không phụ thuộc M3b, M7.
>
> **Mức ưu tiên:** P2, tùy chọn ([spec-v2](spec-v2.md) B4, B7: "M8 tùy chọn, làm sau"). Không nằm trong kịch bản demo B2. Mọi phần của module chạy sau cờ `Erp:Enabled` (mặc định `false`), nên tắt cờ thì hệ thống và bộ test hiện có không đổi gì.
> Nguồn: [spec.md](spec.md) "Module 8 — ERP Integration"; spec v2 A2 #29, B4, B10 (không làm shipment/ASN).

---

## 0. Cần user duyệt trước khi code

Module này thêm những thứ CLAUDE.md yêu cầu hỏi trước. Spec đề xuất như dưới; user duyệt xong mới làm bước 1, và cập nhật CLAUDE.md mục 3–4 theo.

**Trạng thái (26/11/2026):** đã duyệt hết: D1, D3 (bước 3), D4 (bước 1), D5 (bước 2), D6 (theo hợp đồng bước 1), D2 (bước 7).

| # | Đề xuất | Lý do |
| --- | --- | --- |
| D1 | Package `RabbitMQ.Client` (7.x, Apache 2.0 / MPL) cho Infrastructure và MockErp | spec.md chốt RabbitMQ cho M8 ("chỉ thêm lại nếu làm M8") |
| D2 | Package `Testcontainers.RabbitMq` cho IntegrationTests | Test thật với broker, như Mosquitto ở M4 |
| D3 | Project mới `src/MiniMes.MockErp` (net10.0, console) → chỉ tham chiếu `Contracts` | Giống `MachineSimulator`: chương trình riêng, chỉ chung hợp đồng message với MES. Cập nhật `DependencyTests` |
| D4 | Service `rabbitmq` (`rabbitmq:4-management`) trong `docker-compose.yml`, profile `erp` | Không bật thì `docker compose up` như cũ |
| D5 | Bảng mới `InboxMessage`, `OutboxMessage`; filtered unique index trên `WorkOrder.ExternalRef` | Mục 2.2–2.4 |
| D6 | Phạm vi message: `ProductionOrderReleased`, `ProductionOrderCancelled` (xuống); `ProductionConfirmation`, `GoodsIssue` (lên); `ErpAck` (ERP trả kết quả xử lý) | Đủ để kể chuyện interface hai chiều. Không làm item master, BOM từ ERP (M1 đã có import Excel), không sửa số lượng lệnh khi đang chạy |

---

## 1. Kiến thức nghiệp vụ MES

### 1.1 Bức tranh tổng thể

Theo ISA-95, ERP ở **Level 4** (kế hoạch, mua hàng, tồn kho theo giá trị, giá thành), MES ở **Level 3** (thực thi trên xưởng). Hai hệ trao đổi qua một **interface**:

```
              ERP (SAP, Oracle, Odoo...)                                MES
 ┌───────────────────────────────────────┐            ┌───────────────────────────────────────┐
 │ MRP tính nhu cầu → Production Order   │ ── (1) ──▶ │ WO Draft (ExternalRef = số lệnh ERP)  │
 │   (PO 1000123: 200 PCB-A, Line 1)     │            │ Planner kiểm tra, Release, chạy       │
 │                                       │            │                                       │
 │ Confirmation: +197 đạt, 3 phế        │ ◀── (2) ── │ WO Completed: đếm từ ScanLog/Serial    │
 │ Goods Receipt thành phẩm (mvt 101)    │            │                                       │
 │ Goods Issue NVL theo lot (mvt 261)    │ ◀── (3) ── │ Tiêu hao từ SerialComponent (M6)       │
 │ Giá thành lệnh, tồn kho, kế toán      │            │                                       │
 └───────────────────────────────────────┘            └───────────────────────────────────────┘
```

- **(1) Chiều xuống:** ERP biết *làm cái gì, bao nhiêu, khi nào* (từ đơn hàng và MRP). MES không tự nghĩ ra kế hoạch tổng; nó nhận lệnh rồi chia ra line, ca, serial.
- **(2), (3) Chiều lên:** ERP cần biết *đã làm được bao nhiêu và tốn những gì* để cập nhật tồn kho thành phẩm, trừ tồn NVL, tính giá thành. ERP không biết từng serial; nó chỉ cần số tổng theo lệnh (và lot nếu NVL quản lý theo lot).

**Vì sao nhà máy cần.** Không có interface thì kế toán kho nhập tay số liệu cuối ca từ báo cáo MES vào SAP: chậm 1 ngày, sai số, và tồn kho trên ERP không khớp với thực tế (thiếu NVL trên hệ thống trong khi kho vẫn còn, hoặc ngược lại).

**Ai dùng.** Không ai "dùng" interface trực tiếp. Người liên quan: Planner (thấy WO từ ERP xuất hiện), kế toán kho/PP key user phía ERP (thấy confirmation), và **IT MES**: người theo dõi interface và xử lý khi message lỗi. Ở KCN, xử lý lỗi interface MES–ERP là việc hằng ngày của vị trí IT MES (spec.md M8).

### 1.2 Khái niệm & thuật ngữ

| Khái niệm | Nghĩa | Ví dụ trong dự án |
| --- | --- | --- |
| **Production order (lệnh sản xuất ERP)** | Lệnh do ERP tạo: item, số lượng, ngày, nơi sản xuất | `PO 1000123`, 200 `PCB-A`, line `L1` |
| **ExternalRef** | Số lệnh ERP lưu trên WO của MES để đối chiếu hai bên | `WorkOrder.ExternalRef = "1000123"` (cột có từ M2) |
| **Confirmation (xác nhận sản lượng)** | MES báo ERP số lượng đạt (yield) và phế (scrap) của lệnh | Yield 197, Scrap 3, `Final = true` |
| **Goods Receipt (GR, nhập kho thành phẩm)** | ERP tăng tồn thành phẩm. Trong SAP là movement type **101** | MockErp tự GR khi nhận confirmation (như SAP cấu hình auto-GR) |
| **Goods Issue (GI, xuất NVL cho lệnh)** | ERP trừ tồn NVL đã dùng cho lệnh. SAP: movement type **261** | `RES-10K` lot `L2611...` 400 pcs |
| **Backflush** | Trừ NVL **tự động theo định mức BOM** khi báo sản lượng, thay vì ghi từng lần xuất | Dự án gửi **số thực tế** từ `SerialComponent`, không phải định mức × số lượng (mục 1.4 I8) |
| **Message / interface** | Một gói dữ liệu đi giữa hai hệ, có loại, phiên bản, ID | `ProductionConfirmation` v1, `MessageId = guid` |
| **ACK nghiệp vụ** | Bên nhận báo đã **xử lý** xong (được chấp nhận hay bị từ chối, vì sao) | `ErpAck { Result = Rejected, Code = PERIOD_CLOSED }` |
| **Idempotent receiver** | Nhận cùng một message 2 lần mà kết quả như nhận 1 lần | Inbox có `MessageId` unique |
| **Transactional Outbox** | Ghi message cần gửi vào bảng trong **cùng transaction** với thay đổi nghiệp vụ; một worker gửi sau | WO Completed + `OutboxMessage` cùng commit |
| **Dead letter (DLQ)** | Hàng đợi chứa message không xử lý được sau nhiều lần thử | `mes.erp-in.dlq` |
| **Posting period (kỳ kế toán)** | ERP chỉ cho ghi nhận vào kỳ đang mở; kỳ đã khóa thì từ chối | MockErp lệnh `period close` để tạo lỗi nghiệp vụ |

**Interface ngoài đời đi bằng gì.** Ít khi là RabbitMQ. Bạn sẽ gặp:

| Cách | Mô tả | Hay gặp ở |
| --- | --- | --- |
| **Bảng trung gian (interface table)** | Hai bên cùng đọc/ghi một bảng trong DB, cột cờ `IF_FLAG` = `N` (mới) / `Y` (đã xử lý) / `E` (lỗi) | Nhà máy Hàn/Nhật ở VN, hệ MES tự phát triển. Rất phổ biến |
| **File CSV/XML qua thư mục chia sẻ/FTP** | Một bên thả file, bên kia quét thư mục | Hệ cũ, ERP nhỏ |
| **SAP IDoc / RFC / BAPI** | Chuẩn của SAP: IDoc `LOIPRO` (production order), `MATMAS` (material); BAPI `BAPI_PRODORDCONF_CREATE_TT` (confirmation), `BAPI_GOODSMVT_CREATE` (goods movement) | Nhà máy dùng SAP |
| **Middleware / message queue** | SAP PI/PO, SAP Integration Suite, MuleSoft, RabbitMQ, Kafka | Tập đoàn lớn, nhiều hệ |
| **REST / OData** | ERP đời mới (S/4HANA Cloud, Odoo) | Dự án mới |

Dự án chọn **RabbitMQ** (spec.md M8). Khi phỏng vấn, điều quan trọng không phải là công cụ mà là 5 vấn đề chung của **mọi** cách: định dạng/hợp đồng dữ liệu, không mất, không trùng, xử lý lỗi nghiệp vụ, giám sát. Bảng trung gian chỉ là "queue làm bằng bảng SQL" với cùng 5 vấn đề đó (mục 4).

### 1.3 Một ngày ở xưởng

Nhân vật: **Lan** (Planner), **Duy** (IT MES), **chị Thảo** (key user PP/MM phía ERP), **Tuấn** (Supervisor).

**07:30.** MRP chạy đêm qua tạo 3 lệnh trên ERP. Chị Thảo release lệnh `1000123` (200 `PCB-A`, line `L1`) và `1000124` (150 `PCB-B`, line `L1`). ERP gửi 2 message `ProductionOrderReleased`.

**07:31.** MES nhận lệnh `1000123`: item `PCB-A` có, UoM `PCS` khớp, line `L1` có → tạo `WO-2611-00061` ở trạng thái Draft, `ExternalRef = 1000123`. Lan thấy WO mới trong danh sách, kiểm tra rồi Release như M2.

**07:31.** Lệnh `1000124` bị từ chối: `PCB-B` đã có trên ERP nhưng **chưa có trong master data của MES** (`ITEM_NOT_FOUND`). Không có WO nửa vời nào được tạo; ERP nhận ACK `Rejected`. Interface Monitor hiện 1 dòng đỏ.

**08:15.** Duy mở Interface Monitor, đọc payload và lỗi, gọi kỹ sư công nghệ import master data `PCB-B` (M1). 09:00 có item, Duy bấm **Reprocess**: MES xử lý lại đúng message cũ, tạo WO. Không cần ERP gửi lại.

**10:00.** Do mạng chập chờn, ERP gửi lại lệnh `1000123` lần nữa (cùng `MessageId`). MES thấy `MessageId` đã có trong Inbox → bỏ qua. Không có WO thứ hai.

**15:40.** `WO-2611-00061` Completed: 197 đạt, 3 phế (scrap ở Repair). Trong **cùng transaction** chuyển trạng thái, MES ghi 2 dòng Outbox: `ProductionConfirmation` (197/3) và `GoodsIssue` (tiêu hao thực tế theo item và lot).

**15:40–15:55.** RabbitMQ đang được bảo trì (restart). Dispatcher thử gửi, thất bại, đợi 5 s, 10 s, 20 s, ... Message vẫn nằm an toàn trong DB. 15:55 broker lên lại, message được gửi, ERP xử lý, ACK `Accepted`. Tồn thành phẩm trên ERP +197.

**Ngày 1 tháng sau, 00:20.** Ca đêm hoàn thành 1 WO, nhưng kế toán đã **khóa kỳ** tháng trước lúc 00:00. ERP trả ACK `Rejected: PERIOD_CLOSED`. Dòng đỏ trong Monitor. Sáng ra Duy báo chị Thảo, kỳ được mở tạm, Duy bấm **Resend**. Lần này `Accepted`.

**Cuối ngày.** Duy mở tab **Reconciliation**: "WO Completed nhưng confirmation chưa được ERP chấp nhận" = 0 dòng. Hai hệ khớp.

### 1.4 Quy tắc nghiệp vụ & lý do tồn tại

| # | Quy tắc | Lý do |
| --- | --- | --- |
| I1 | Mỗi message có `MessageId` (GUID) do **bên gửi** sinh, không đổi khi gửi lại | Bên nhận dựa vào nó để khử trùng; sinh mới mỗi lần gửi lại thì khử trùng vô dụng |
| I2 | MES nhận cùng `MessageId` lần thứ hai → bỏ qua, ACK với broker, không làm gì thêm (Inbox unique) | Broker và ERP đều có thể gửi lại (at-least-once) |
| I3 | Một số lệnh ERP chỉ tạo **tối đa một WO đang hiệu lực** (unique có lọc trên `ExternalRef`, bỏ qua WO `Cancelled`) | Lớp bảo vệ thứ hai: ERP gửi lại cùng lệnh với `MessageId` mới (lỗi phía ERP) vẫn không sinh WO trùng |
| I4 | Lệnh từ ERP được kiểm tra **toàn bộ** trước khi tạo WO: item tồn tại và active, có BOM/routing approved, UoM khớp `Item.Uom`, line tồn tại, số lượng > 0, ngày hợp lệ. Sai một điểm → không tạo gì, lưu lỗi | "Không tạo WO nửa vời" (spec.md). Cùng tinh thần import Excel M1 |
| I5 | WO tạo từ ERP luôn ở **Draft**; Planner vẫn là người Release | MES chịu trách nhiệm thực thi: kiểm tra vật tư, line trước khi chạy. ERP không được ép line chạy |
| I6 | Lỗi **nghiệp vụ** (dữ liệu sai) không retry tự động: lưu `Failed`, chờ người sửa rồi Reprocess. Lỗi **kỹ thuật** (DB, mạng) thì retry có backoff | Retry lỗi dữ liệu 100 lần vẫn lỗi, chỉ làm đầy log và chặn hàng đợi |
| I7 | `ProductionOrderCancelled`: hủy WO nếu WO còn hủy được (rule R7 của M2: chưa có sản lượng). Không hủy được → từ chối, báo lại ERP bằng ACK `Rejected` | ERP không được xóa dữ liệu thực thi đã xảy ra ở xưởng |
| I8 | Confirmation và Goods Issue được ghi vào Outbox **trong cùng transaction** với việc WO chuyển sang `Completed` (tự động hoặc bằng tay) | Không bao giờ có "WO Completed mà quên báo ERP", hay "đã báo ERP mà WO rollback" |
| I9 | Số liệu gửi lên là **số thực tế**: Yield = `QtyGoodLastStep`, Scrap = số serial `Scrapped` của WO, GI = tổng `SerialComponent.Qty` theo (item, lot) | ERP cần tồn kho thật. Backflush theo định mức sẽ lệch khi có rework, thay linh kiện ở Repair |
| I10 | Mỗi WO chỉ có đúng **một** confirmation final và một goods issue (khóa nghiệp vụ `(MessageType, WoNo)` unique trong Outbox) | Bấm Complete hai lần, hay retry handler, không sinh 2 confirmation |
| I11 | Message cùng một WO đi **theo thứ tự**: GI trước confirmation; message sau không gửi khi message trước của cùng WO chưa gửi được | ERP trừ NVL trước khi nhập thành phẩm (giá thành đúng); tránh confirmation đến khi GI còn kẹt |
| I12 | ERP trả ACK nghiệp vụ. Outbox phân biệt `Sent` (broker đã nhận) và `Acknowledged`/`Rejected` (ERP đã xử lý) | "Gửi được" không có nghĩa là "ERP đã ghi sổ". Chỉ `Acknowledged` mới là xong |
| I13 | Sau `MaxAttempts` lần gửi thất bại → `Failed`, cần người xử lý. Message chờ quá 15 phút → cảnh báo trên Monitor | Lỗi interface phải được nhìn thấy trước khi kế toán phát hiện cuối tháng |
| I14 | Reprocess, Resend, "Mark resolved" chỉ Admin; có lý do; ghi audit | Can thiệp tay vào interface là thao tác nhạy cảm |

### 1.5 Sai lầm/sự cố thường gặp ngoài đời

| Sự cố | Hậu quả | Cách module phòng |
| --- | --- | --- |
| Gọi API ERP ngay trong transaction hoàn thành WO | ERP chậm → khóa DB lâu; ERP lỗi → WO không complete được, line đứng | Outbox (I8): transaction chỉ ghi DB, gửi sau |
| Commit WO rồi mới gửi message (không outbox) | Process chết giữa hai bước → mất confirmation vĩnh viễn, tồn kho ERP lệch | Outbox + dispatcher quét lại sau restart |
| Gửi lại mà không có ID | ERP nhập kho thành phẩm 2 lần | I1, I2 ở cả hai phía |
| Mã vật tư chưa có ở MES / UoM khác (`EA` vs `PCS`, `KG` vs `G`) | WO sai hoặc không tạo được | I4: kiểm tra trước, lưu lỗi rõ ràng, Reprocess |
| Một message lỗi kẹt đầu hàng đợi, chặn tất cả phía sau (poison message) | Interface "chết" cả ngày | Lỗi nghiệp vụ: ACK broker + lưu `Failed`; lỗi lạ lặp lại: DLQ |
| Khóa kỳ kế toán lúc nửa đêm | Confirmation ca đêm bị từ chối, không ai biết | ACK nghiệp vụ (I12) + Monitor + cảnh báo (I13) |
| Backflush theo định mức trong khi thực tế thay linh kiện ở Repair | Tồn NVL trên ERP âm/dư | I9 gửi số thực tế |
| Không ai theo dõi interface | Phát hiện lệch khi kiểm kê cuối tháng, truy lại cực khổ | Monitor, tuổi message cũ nhất, Reconciliation |

### 1.6 Bảng thuật ngữ

| English | Tiếng Việt | 日本語 | Giải thích ngắn |
| --- | --- | --- | --- |
| ERP interface | Giao tiếp MES–ERP | ERP連携 (れんけい) / インターフェース | Kênh trao đổi dữ liệu giữa hai hệ |
| Production order | Lệnh sản xuất | 製造指図 (せいぞうさしず) | Lệnh do ERP tạo |
| Confirmation | Xác nhận sản lượng | 実績報告 (じっせきほうこく) | Báo số đạt/phế về ERP |
| Goods receipt | Nhập kho | 入庫 (にゅうこ) | Tăng tồn kho |
| Goods issue | Xuất kho | 出庫 (しゅっこ) / 払出 (はらいだし) | Trừ tồn NVL cho lệnh |
| Backflush | Trừ lùi theo định mức | バックフラッシュ | Trừ NVL tự động theo BOM |
| Posting period | Kỳ kế toán | 会計期間 / 締め (しめ) | Kỳ được phép ghi sổ |
| Reconciliation | Đối soát | 突合 (とつごう) | So số liệu hai hệ |
| Retry / Resend | Gửi lại | 再送 (さいそう) | Gửi lại message lỗi |

---

## 2. Kiến thức lập trình

### 2.1 Hợp đồng message (Contracts) và RabbitMQ

**Envelope chung.** Mọi message có phần đầu giống nhau, phần thân theo loại:

```csharp
// MiniMes.Contracts/Erp/ErpMessages.cs
public sealed record ErpEnvelope(
    Guid MessageId,            // I1: bên gửi sinh, giữ nguyên khi gửi lại
    string MessageType,        // "ProductionOrderReleased", ...
    int SchemaVersion,         // 1; tăng khi đổi hợp đồng không tương thích
    DateTime OccurredAtUtc,
    string Source,             // "MockErp" | "MiniMes"
    JsonElement Payload);

public sealed record ProductionOrderReleased(string ErpOrderNo, string ItemCode, decimal Qty, string Uom,
    string LineCode, DateTime PlannedStartUtc, DateTime PlannedEndUtc, int Priority);
public sealed record ProductionOrderCancelled(string ErpOrderNo, string Reason);
public sealed record ProductionConfirmation(string ErpOrderNo, string WoNo, int YieldQty, int ScrapQty,
    bool Final, DateTime ConfirmedAtUtc);
public sealed record GoodsIssue(string ErpOrderNo, string WoNo, IReadOnlyList<GoodsIssueLine> Lines);
public sealed record GoodsIssueLine(string ItemCode, string LotNo, decimal Qty, string Uom);
public sealed record ErpAck(Guid OriginalMessageId, string Result /* Accepted | Rejected */, string? Code, string? Text);
```

`Qty` trong `ProductionOrderReleased` là `decimal` vì ERP gửi số thập phân; MES kiểm tra là số nguyên dương (WO đếm theo serial). Ví dụ JSON của từng loại lưu ở `docs/erp-interface.md` (tài liệu interface, mục bước 1): ngoài đời đây là "interface specification" mà hai đội ký với nhau.

**RabbitMQ trong 5 câu.** Producer gửi vào **exchange**; exchange chuyển tới **queue** theo **routing key** và **binding**; consumer đọc từ queue và **ack** từng message; message chưa ack khi consumer chết sẽ được giao lại (at-least-once); queue có thể khai báo **dead-letter exchange** để message bị `nack` không requeue đi vào DLQ.

Topology của dự án (**[Đã chốt ở bước 3]** cả MES và MockErp khai báo **toàn bộ** lúc khởi động, idempotent, tham số lấy từ `ErpTopology`: exchange không có queue nào bind sẽ bỏ message, nên bên gửi chạy trước bên nhận vẫn không mất gì):

```
MockErp ──publish──▶ exchange "erp.out" (direct) ──"order"──▶ queue "mes.erp-in"  ──▶ MES ErpInboundConsumer
                                                 ──"ack"────▶ queue "mes.erp-ack" ──▶ MES ErpAckConsumer
MES     ──publish──▶ exchange "mes.out" (direct) ──"erp"────▶ queue "erp.mes-in"  ──▶ MockErp
                     dead letter: "mes.erp-in" → exchange "dlx" → queue "mes.erp-in.dlq"
```

Queue `durable`, message `persistent` (DeliveryMode 2): broker restart không mất message đã nhận.

**RabbitMQ.Client 7.x là API async** (`CreateConnectionAsync`, `CreateChannelAsync`, `BasicPublishAsync`, `AsyncEventingBasicConsumer`). Nhiều bài trên mạng viết cho 6.x (đồng bộ `IModel`). Đối chiếu tài liệu đúng phiên bản; snippet dưới chưa biên dịch.

```csharp
// Publisher confirm: BasicPublishAsync chỉ hoàn thành khi broker đã nhận (và ghi xuống đĩa với message persistent)
var options = new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true);
await using var ch = await conn.CreateChannelAsync(options, ct);
var props = new BasicProperties { MessageId = msg.MessageId.ToString(), Persistent = true, ContentType = "application/json", Type = msg.MessageType };
await ch.BasicPublishAsync("mes.out", "erp", mandatory: true, props, body, ct);   // ném lỗi nếu broker nack
```

**Bẫy.** (1) Không có publisher confirm thì `BasicPublish` "thành công" chỉ có nghĩa là đã ghi vào socket; broker chết lúc đó là mất message. (2) `autoAck: true` ở consumer = broker coi như đã giao ngay khi gửi đi; consumer chết giữa chừng là mất. Luôn dùng manual ack **sau khi commit DB**. (3) Một `IChannel` không dùng chung giữa nhiều thread đồng thời; connection thì dùng chung được.

### 2.2 Chiều xuống: Inbox + idempotent consumer

**Vấn đề.** RabbitMQ giao **ít nhất một lần**: consumer commit DB xong nhưng chết trước khi `BasicAck` → message được giao lại. ERP cũng có thể gửi lại. Cần nhận 2 lần mà kết quả như 1 lần.

**Giải pháp.** Bảng `InboxMessage` với `MessageId` là khóa chính. Consumer làm **trong một transaction**: insert dòng inbox + xử lý nghiệp vụ, commit, rồi mới ack broker.

| Entity | Cột | Ghi chú |
| --- | --- | --- |
| `InboxMessage` | MessageId (PK, `uniqueidentifier`), MessageType, SchemaVersion, Source, OccurredAt, PayloadJson (`nvarchar(max)`), ReceivedAt, Status (`Received`/`Processed`/`Failed`), ErrorCode, ErrorText, Attempts, ProcessedAt, ResultRef (WoNo tạo ra), LastManualAction/By/Reason/At, ResolvedAt | Reprocess cập nhật Status. **[Đã chốt ở bước 2]** xem ghi chú bước 2 |

```csharp
// MiniMes.Application/Integration/ImportProductionOrder.cs (rút gọn)
public async Task<InboundResult> Handle(ImportProductionOrderCommand cmd, CancellationToken ct)
{
    await using var tx = await _db.Database.BeginTransactionAsync(ct);
    var inbox = InboxMessage.Receive(cmd.Envelope, _time.GetUtcNow().UtcDateTime);
    _db.InboxMessages.Add(inbox);
    try { await _db.SaveChangesAsync(ct); }                       // PK trùng → message đã nhận rồi (I2)
    catch (DbUpdateException e) when (e.IsUniqueViolation()) { return InboundResult.Duplicate; }

    var order = cmd.Envelope.Payload.Deserialize<ProductionOrderReleased>()!;
    var errors = await _validator.ValidateAsync(order, ct);         // I4: item, UoM, BOM/routing, line, qty, ngày
    if (errors.Count > 0)
    {
        inbox.Fail(errors[0].Code, string.Join("; ", errors.Select(e => e.Text)));   // I6: lỗi dữ liệu, không retry
        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return InboundResult.Rejected(errors);                     // consumer vẫn ack broker; ACK Rejected gửi về ERP qua outbox
    }

    var wo = await _workOrders.CreateDraftFromErpAsync(order, ct);   // dùng lại logic tạo WO của M2 + ExternalRef
    inbox.Done(wo.WoNo, _time.GetUtcNow().UtcDateTime);
    await _db.SaveChangesAsync(ct);                                // unique ExternalRef (I3) → 409, coi như Duplicate nghiệp vụ
    await tx.CommitAsync(ct);
    return InboundResult.Created(wo.WoNo);
}
```

Phân loại kết quả ở consumer (Infrastructure):

| Kết quả | Hành động với broker | Ghi chú |
| --- | --- | --- |
| Created, Duplicate, Rejected (lỗi dữ liệu) | `BasicAck` | Đã có dấu vết trong DB; không cần broker giữ nữa |
| Payload không đọc được (JSON hỏng, thiếu `MessageId`) | `BasicNack(requeue: false)` → DLQ | Không lưu được vào Inbox vì không có khóa; DLQ là nơi duy nhất còn giữ nó |
| Lỗi kỹ thuật (DB timeout, deadlock) | Không ack; retry trong process với backoff (Polly, 3 lần) rồi `BasicNack(requeue: true)` | Message quay lại hàng đợi; Inbox chưa có dòng vì transaction đã rollback |

**ExternalRef unique có lọc** (giống filtered index M3b mục 2.1):

```csharp
b.HasIndex(x => x.ExternalRef).IsUnique()
 .HasFilter("[ExternalRef] IS NOT NULL AND [Status] <> 'Cancelled'");
```

**Bẫy.** (1) Ack broker **trước** khi commit DB → DB lỗi là mất lệnh. (2) Kiểm tra trùng bằng `AnyAsync(MessageId)` rồi mới insert → hai consumer cùng lúc đều thấy "chưa có". Để DB chặn bằng PK (cùng ý "unique index, không lock trong bộ nhớ" của CLAUDE.md). (3) `prefetchCount` mặc định không giới hạn → consumer kéo cả nghìn message vào RAM; đặt `BasicQos(prefetchCount: 10)`.

### 2.3 Chiều lên: Transactional Outbox

**Vấn đề "dual write".** WO Completed cần (a) ghi DB và (b) gửi message. Không có transaction nào bao trùm cả SQL Server lẫn RabbitMQ. Gửi trước rồi commit: commit lỗi → ERP nhận confirmation của WO chưa xong. Commit trước rồi gửi: process chết giữa hai bước → mất message.

**Giải pháp.** Chỉ ghi DB: thay đổi nghiệp vụ + dòng `OutboxMessage`, **cùng transaction**. Một worker khác đọc Outbox và gửi.

| Entity | Cột | Ghi chú |
| --- | --- | --- |
| `OutboxMessage` | Id (`bigint` identity, thứ tự gửi), MessageId (`uniqueidentifier`, unique), MessageType, AggregateKey (WoNo), PayloadJson, Status (`Pending`/`Sent`/`Acknowledged`/`Rejected`/`Failed`), Attempts, NextAttemptAt, LastError, CreatedAt, SentAt, AckAt, AckCode, AckText, LastManualAction/By/Reason/At, ResolvedAt | Unique `(MessageType, AggregateKey)` cho I10, trừ `ErpAck` **[Đã chốt ở bước 2]** |

**Khi nào ghi.** Có 2 chỗ WO thành `Completed`: `ScanExecutor` (tự động khi đủ sản lượng, `TryAutoComplete`) và `CompleteWorkOrder` (Supervisor bấm tay). Thay vì sửa cả hai, phát một MediatR notification `WorkOrderCompleted(WoId)` ở cả hai chỗ, **trong transaction đang mở** (cùng khuôn `SerialScannedOk` → `RecordConsumptionHandler` của M6). **[Đã chốt ở bước 5]** Trong `ScanExecutor`, sự kiện phát **sau** `SerialScannedOk`, không phải ngay chỗ `TryAutoComplete`: chính scan hoàn thành WO còn phải ghi tiêu hao của board cuối (bước cuối có thể tiêu hao vật tư), phát sớm thì goods issue thiếu linh kiện của board đó. Handler `EnqueueErpMessages`:

```csharp
public async Task Handle(WorkOrderCompleted e, CancellationToken ct)
{
    if (!_options.Value.Enabled) return;                               // Erp:Enabled = false → không làm gì
    var wo = await _db.WorkOrders.AsNoTracking().SingleAsync(w => w.Id == e.WoId, ct);
    if (wo.ExternalRef is null) return;                                // WO tạo tay trong MES: ERP không biết lệnh này

    var gi = await BuildGoodsIssueAsync(wo, ct);                       // SUM(SerialComponent.Qty) GROUP BY ItemId, LotId (I9)
    var conf = new ProductionConfirmation(wo.ExternalRef, wo.WoNo, e.QtyGood, await ScrapCountAsync(wo.Id, ct), Final: true, _now);
    _db.OutboxMessages.Add(OutboxMessage.Create("GoodsIssue", wo.WoNo, gi, _now));          // Id nhỏ hơn → gửi trước (I11)
    _db.OutboxMessages.Add(OutboxMessage.Create("ProductionConfirmation", wo.WoNo, conf, _now));
    // không SaveChanges ở đây: transaction của người gọi lưu tất cả, hoặc không lưu gì
}
```

**Bẫy.** (1) Handler mở transaction riêng hoặc tự `SaveChanges` sau commit → mất tính nguyên tử. (2) Dùng `QtyGood` đọc lại từ entity đã load: bộ đếm được cập nhật bằng SQL (M3), entity có thể cũ. Truyền số vừa ghi qua notification, như `TryAutoComplete(qtyGoodLastStep)` đang làm. (3) WO tạo tay (`ExternalRef = null`) không gửi gì: ERP không có lệnh tương ứng để nhận confirmation.

### 2.4 Outbox dispatcher: retry, backoff, thứ tự, ACK nghiệp vụ

`OutboxDispatcher` là `BackgroundService` với `PeriodicTimer` (2 s), dùng `TimeProvider` để test bằng `FakeTimeProvider`.

```
mỗi tick:
  batch = 20 dòng Status = Pending AND NextAttemptAt <= now, ORDER BY Id
          bỏ dòng có dòng Pending/Failed khác cùng AggregateKey với Id nhỏ hơn      (I11)
  với từng dòng:
     BasicPublishAsync(..., MessageId) có publisher confirm
       ok   → Status = Sent, SentAt = now
       lỗi  → Attempts++, LastError, NextAttemptAt = now + Backoff(Attempts)
              Attempts >= MaxAttempts (10) → Status = Failed                          (I13)
```

`Backoff` là **hàm thuần** trong Domain, unit test bảng: 5 s, 10 s, 20 s, 40 s… tối đa 10 phút, cộng jitter ±20% (jitter lấy từ tham số để test được). Vì sao lưu `NextAttemptAt` trong DB thay vì chỉ dùng Polly: restart API không làm mất lịch retry, và Monitor thấy được "lần thử tiếp theo lúc nào". Polly vẫn dùng cho **kết nối** RabbitMQ (reconnect), giống M4b.

**At-least-once, hiệu ứng exactly-once.** Publish thành công nhưng API chết trước khi ghi `Sent` → lần sau gửi lại cùng `MessageId`. MockErp khử trùng bằng `MessageId` (bảng processed của nó) → ERP chỉ ghi sổ một lần. Đây là câu trả lời chuẩn cho "làm sao không gửi trùng": **không thể đảm bảo gửi đúng 1 lần qua mạng; đảm bảo gửi ít nhất 1 lần + bên nhận idempotent**.

**ACK nghiệp vụ.** `ErpAckConsumer` nhận `ErpAck` → tìm `OutboxMessage` theo `OriginalMessageId` → `Acknowledged` hoặc `Rejected(Code, Text)`. Quy tắc phía MockErp: chỉ lưu `MessageId` vào bảng "đã xử lý" khi **chấp nhận**; bị từ chối thì không lưu, nên Resend cùng `MessageId` sau khi sửa (mở kỳ) sẽ được xử lý lại. MES cũng gửi `ErpAck` cho lệnh xuống bị từ chối (I7, I4), đi qua chính Outbox (`AggregateKey = ErpOrderNo`).

**[Đã chốt ở bước 6]** Dòng `ErpAck` (MES trả lời lệnh bị từ chối) dừng ở `Sent`: ERP không trả lời một lời trả lời, nên với loại này `Sent` là trạng thái cuối; health chỉ đếm `Pending`/`Failed`/`Rejected`, không bị ảnh hưởng.

**Trạng thái Outbox (state machine trong Domain):**

```
Pending ──publish ok──▶ Sent ──ack Accepted──▶ Acknowledged
   │  ▲                   └──ack Rejected──▶ Rejected ──Resend──▶ Pending
   │  └──── Resend ───────────────────────────────────────────┐
   └──hết lần thử──▶ Failed ──Resend──▶ Pending                │
                     Failed/Rejected ──MarkResolved(lý do)──▶ (giữ trạng thái, ghi ResolvedBy)
```

**Bẫy.** (1) Một message lỗi mãi (`Failed`) mà dispatcher vẫn gửi các message sau của **cùng WO** → ERP nhận confirmation khi GI chưa có (I11). (2) Query batch không có index → quét cả bảng mỗi 2 giây. Index `(Status, NextAttemptAt) INCLUDE (AggregateKey)` có lọc `WHERE Status = 'Pending'`. (3) Chạy 2 instance API → 2 dispatcher gửi trùng (vẫn an toàn nhờ idempotent receiver, nhưng phí). Dự án chạy một instance; nếu cần, "claim" dòng bằng `UPDATE TOP (20) ... WITH (UPDLOCK, READPAST) OUTPUT inserted.*`, ghi ở mục 4.

### 2.5 MockErp

Console app như `MachineSimulator`: đọc lệnh từ bàn phím, lưu trạng thái trong SQLite (`mockerp.db`) để restart không quên.

| Lệnh | Việc |
| --- | --- |
| `order PCB-A 200 L1 [PCS]` | Tạo production order (số `1000xxx`), publish `ProductionOrderReleased` |
| `cancel 1000123` | Publish `ProductionOrderCancelled` |
| `resend 1000123` | Gửi lại message cũ **cùng MessageId** (test I2) |
| `resend-new 1000123` | Gửi lại **MessageId mới** (giả lập ERP lỗi, test I3) |
| `period close` / `period open` | Khóa/mở kỳ: confirmation/GI đến khi khóa → ACK `Rejected PERIOD_CLOSED` |
| `orders`, `stock` | Xem lệnh (Released/Confirmed), tồn kho thành phẩm và NVL (đổi theo GR/GI) |

Bảng SQLite: `Orders`, `ProcessedMessages(MessageId PK)`, `Stock(ItemCode, LotNo, Qty)`. Xử lý một message đến = 1 transaction SQLite: kiểm tra `ProcessedMessages` → nếu có thì gửi lại ACK `Accepted` (ACK cũ có thể đã mất) và dừng; nếu chưa → ghi sổ + insert `ProcessedMessages` → commit → publish `ErpAck` → ack broker. **[Đã chốt ở bước 3]** ACK nghiệp vụ gửi **trước** khi ack broker: chết ở giữa thì broker giao lại, message đã ghi sổ nên `Accepted` được gửi lại; làm ngược thì ACK nghiệp vụ mất hẳn.

### 2.6 Interface Monitor và đối soát

API (`IntegrationController`, Admin; Planner, Supervisor chỉ đọc):

| Endpoint | Việc |
| --- | --- |
| `GET /api/integration/inbox?status=&from=&to=` | Danh sách message nhận, lọc theo trạng thái |
| `GET /api/integration/outbox?status=&woNo=` | Danh sách message gửi |
| `GET /api/integration/messages/{messageId}` | Chi tiết + payload JSON |
| `POST /api/integration/inbox/{messageId}/reprocess` | Xử lý lại message `Failed` từ payload đã lưu (I6, I14) |
| `POST /api/integration/outbox/{messageId}/resend` | `Failed`/`Rejected` → `Pending`, `Attempts = 0` (I14) |
| `POST /api/integration/messages/{messageId}/resolve` | Đánh dấu đã xử lý ngoài hệ thống (ví dụ key user nhập tay trên ERP), bắt buộc lý do |
| `GET /api/integration/health` | Số `Pending`, `Failed`, `Rejected`; tuổi message Pending cũ nhất; trạng thái kết nối broker |
| `GET /api/integration/reconciliation?from=&to=` | WO có `ExternalRef`, đã Completed, mà confirmation chưa `Acknowledged` |

WPF BackOffice: màn hình `InterfaceMonitorView` với 3 tab (Inbound, Outbound, Reconciliation), dòng tô màu theo trạng thái, panel bên phải hiện payload JSON (định dạng đẹp), các nút theo quyền. Thanh trên cùng hiện health; tuổi Pending cũ nhất > 15 phút → nền cam (I13). Tự làm mới bằng SignalR event `IntegrationChanged` (dùng hub có sẵn của M4) hoặc nút Refresh; chọn SignalR nếu hub cho phép thêm event gọn.

### Sơ đồ luồng dữ liệu của module

```
MockErp (console)        RabbitMQ                  MES API (Infrastructure → Application)                    SQL Server
-----------------   --------------------   --------------------------------------------------------   --------------------
order PCB-A 200 ──▶ erp.out → mes.erp-in ─▶ ErpInboundConsumer ─▶ ImportProductionOrder
                                            BEGIN TRAN: INSERT Inbox (PK MessageId) ─────────────────▶ InboxMessage
                                                        validate (I4) → WO Draft + ExternalRef ──────▶ WorkOrder
                                            COMMIT → BasicAck
                                                         ... Planner Release, line chạy (M2–M6) ...
                                            ScanExecutor: TryAutoComplete → WorkOrderCompleted
                                              (cùng TRAN) EnqueueErpMessages: GI + Confirmation ─────▶ OutboxMessage
                                            OutboxDispatcher (2 s): Pending → publish (confirm) → Sent
stock +197      ◀── erp.mes-in ◀── mes.out ◀┘
ProcessedMessages
ErpAck ─────────▶ erp.out → mes.erp-ack ──▶ ErpAckConsumer → Acknowledged / Rejected ─────────────────▶ OutboxMessage
                                            Interface Monitor (WPF) ◀── /api/integration/* ◀─────────── đọc
```

---

## 3. Kế hoạch thực hiện

Tổng khoảng 20 giờ. Làm sau khi user duyệt mục 0. Commit sau mỗi bước.

- [x] **Bước 1 — Hạ tầng RabbitMQ và hợp đồng message (1,5 giờ)**
  - Việc cần làm: service `rabbitmq` (`rabbitmq:4-management`, cổng 5672/15672, healthcheck `rabbitmq-diagnostics -q ping`, user/mật khẩu trong `.env`) profile `erp`; record trong `Contracts/Erp/`; `docs/erp-interface.md`: bảng trường, kiểu, bắt buộc, ví dụ JSON 5 loại message, danh sách mã lỗi (`ITEM_NOT_FOUND`, `ITEM_INACTIVE`, `NO_APPROVED_BOM`, `NO_APPROVED_ROUTING`, `UOM_MISMATCH`, `LINE_NOT_FOUND`, `INVALID_QTY`, `INVALID_DATES`, `ORDER_ALREADY_EXISTS`, `ORDER_NOT_FOUND`, `CANNOT_CANCEL`, `PERIOD_CLOSED`), topology queue.
  - File: `docker-compose.yml`, `.env.example`, `src/MiniMes.Contracts/Erp/*.cs`, `docs/erp-interface.md`.
  - Kiểm tra: `docker compose --profile erp up -d` → management UI `http://localhost:15672` đăng nhập được; unit test serialize/deserialize envelope + payload round-trip cho 5 loại (tên trường camelCase như hợp đồng MQTT).
  - Đã làm (25/11/2026): D4 được duyệt khi user yêu cầu làm bước 1; D1–D3, D5, D6 vẫn chờ duyệt (cần từ bước 2–3). `docker-compose.yml`: service `rabbitmq` (`rabbitmq:4-management`, container `mes-rabbitmq`, profile `erp`, volume `rabbitmq-data`). User/mật khẩu lấy từ `RABBITMQ_USER`/`RABBITMQ_PASSWORD`, không có thì dùng mặc định dev `minimes`/`ChangeMe-Rabbit1`; không dùng `:?` như mật khẩu SQL, vì compose nội suy biến cho cả file kể cả service không bật profile, nên bắt buộc biến sẽ làm hỏng `docker compose up` của người chưa thêm biến vào `.env`. `Contracts/Erp/ErpMessages.cs`: `ErpEnvelope` (`Wrap<T>` sinh `MessageId` mới trừ khi truyền vào, để gửi lại giữ ID theo I1; `ReadPayload<T>` ném lỗi khi sai loại), 5 payload, hằng số `ErpMessageTypes` (lấy theo kiểu record, không gõ chuỗi tay), `ErpSources`, `ErpAckResults`, `ErpErrorCodes`, `ErpTopology` (tên exchange/queue/routing key dùng chung cho MES và MockErp), `ErpJson` (camelCase, UTC ghi `…Z` đến mili giây, đọc được offset `+07:00` và quy về UTC). **Thêm mã `ORDER_NOT_FOUND`** (ERP hủy lệnh MES không có) mà bảng mã ban đầu thiếu. `docs/erp-interface.md`: quy ước, envelope, bảng trường + kiểm tra + mã lỗi từng loại, ví dụ JSON, bảng mã lỗi "ai sửa", topology. Kiểm tra: `docker compose config --services` không profile chỉ có `sqlserver`, `mosquitto`; `--profile erp up -d rabbitmq` → healthy, `GET /api/overview` của management API với `minimes` trả RabbitMQ 4.4.1. Test: unit `Erp/ErpContractTests.cs` (10: round-trip 5 loại trong envelope, camelCase + `Z`, đọc timestamp có offset, đọc sai loại payload → lỗi, `Wrap` giữ/sinh `MessageId`, chỉ 5 record là message). Toàn bộ 1263 unit xanh.

- [x] **Bước 2 — Domain: Inbox, Outbox, backoff + migration (2 giờ)**
  - Việc cần làm: entity `InboxMessage`, `OutboxMessage` với state machine mục 2.4 (`MarkSent`, `MarkFailedAttempt`, `Acknowledge`, `Reject`, `Resend`, `Resolve`); `RetryBackoff.Next(attempts, jitter)` hàm thuần; cấu hình EF (enum lưu chuỗi, index mục 2.3–2.4, unique `(MessageType, AggregateKey)`); filtered unique `WorkOrder.ExternalRef` (mục 2.2); migration `M8_ErpIntegration`; `ErpOptions` (`Enabled`, `MaxAttempts`, `PendingAlertMinutes`, kết nối RabbitMQ).
  - File: `src/MiniMes.Domain/Integration/*.cs`, `src/MiniMes.Infrastructure/Persistence/Configurations/IntegrationConfigurations.cs`, migration.
  - Kiểm tra: unit test state machine (≥ 12 case: chuyển hợp lệ, chuyển sai → `DomainException`, Resend reset Attempts, Resolve thiếu lý do, hết lần thử → Failed) và bảng backoff (attempt 1…12, chặn trần, jitter biên). Integration: 2 WO cùng `ExternalRef` → 409; WO cũ `Cancelled` thì tạo được; 2 outbox cùng `(type, WoNo)` → 409. Migration Down/Up chạy trên DB dev.
  - Đã làm (25/11/2026): D5 được duyệt khi user yêu cầu làm bước 2. `Domain/Integration/`: `RetryBackoff`, `InboxMessage`, `OutboxMessage`, `ManualAction` (+ `Messages` nội bộ kiểm tra người/lý do). **Khác bảng mục 2.2–2.4 (cần user xem lại):** (1) **Inbox có trạng thái `Received`** (chỉ tồn tại trong transaction đang xử lý, dòng đã commit luôn là `Processed`/`Failed`), bỏ `Ignored` (chưa có trường hợp dùng); Reprocess đưa `Failed` → `Received` rồi `Done`/`Fail` lại trong cùng transaction. (2) **Resolve giữ nguyên trạng thái**, đặt `ResolvedAt` (như sơ đồ 2.4) cho cả Inbox; dòng đã Resolve không Resend/Reprocess được nữa (tránh ghi sổ hai lần). (3) **Audit:** hai bảng là `IAuditedColumns` (như `MachineStateHistory` M5), không phải `IAudited`: dispatcher cập nhật dòng mỗi lần thử, audit cả dòng sẽ làm đầy `AuditLog`. Chỉ 4 cột thao tác tay được audit: `LastManualAction`, `LastManualBy`, `LastManualReason`, `LastManualAt` (cột thời gian luôn đổi nên thao tác lặp lại vẫn có dòng audit). Thay cho `ResolvedBy`/`ResolveReason` của bảng 2.3. (4) **ERP có thể trả lời trước khi dispatcher kịp ghi `Sent`** (broker nhận, ERP xử lý và ACK trong vài ms): `Acknowledge`/`Reject` nhận cả `Pending` và `Failed`; `MarkSent` trên dòng đã có trả lời thì không làm gì. `Accepted` là cuối cùng: ACK lặp hoặc `Rejected` cũ đến muộn không ghi đè (trả `false` để log). (5) **Unique `(MessageType, AggregateKey)` lọc `MessageType <> 'ErpAck'`**: một lệnh ERP có thể bị từ chối nhiều lần. (6) **Backoff:** jitter nhân sau khi chặn trần, nên chờ lâu nhất 12 phút. (7) `WorkOrder.Create` thêm tham số `externalRef` (bước 4 dùng), trim, ≤ 50. `ErpOptions` (+ `RabbitMqOptions`, mật khẩu chỉ qua user-secrets/biến môi trường) đăng ký ở Infrastructure, mục `Erp` trong `appsettings.json` với `Enabled: false`. Cấu hình EF `IntegrationConfigurations.cs`: trạng thái lưu chuỗi, `RowVersion` cả hai bảng, PK Inbox là `MessageId` (clustered GUID, chấp nhận được ở vài chục message/ngày), index lọc `IX_OutboxMessages_Due (NextAttemptAt) INCLUDE (AggregateKey) WHERE Status = 'Pending'`, `(AggregateKey, Id)`, `(Status, CreatedAt)`, `(Status, ReceivedAt)`; `UX_WorkOrders_LiveExternalRef` lọc `ExternalRef IS NOT NULL AND Status <> 'Cancelled'`. Migration `M8_ErpIntegration`: Up → Down (về `M7_FaiDefectCode`) → Up chạy trên DB dev. Test: unit `Erp/InterfaceMessageTests.cs` (45: backoff 10 + jitter 4 + tham số sai 4; outbox 18 gồm hết lần thử, cắt lỗi dài, ERP trả lời trước `Sent`, `Rejected` đến muộn sau `Accepted`, Resend giữ `MessageId`, Resend/Resolve sai trạng thái, bị từ chối thì không đổi gì; inbox 5; `ExternalRef` 4), integration `Erp/ErpSchemaTests.cs` (6: một WO hiệu lực mỗi lệnh ERP và WO `Cancelled` không tính; WO không có lệnh ERP không đụng nhau; cùng `MessageId` lần 2 → 409; một GI + một confirmation mỗi WO, `ErpAck` không giới hạn; chỉ thao tác tay có dòng audit (insert và 2 lần thử thất bại: 0 dòng; Resend: đúng 4 cột); Resend và Resolve cùng lúc → một bên 409). Toàn bộ 1308 unit + 480 integration xanh.

- [x] **Bước 3 — MockErp (3 giờ)**
  - Việc cần làm: project `MiniMes.MockErp` (sau khi D3 được duyệt), thêm vào `MiniMes.slnx`, cập nhật `DependencyTests`; SQLite store mục 2.5; khai báo topology; vòng lặp lệnh console; consumer `erp.mes-in` (idempotent, ghi sổ, `ErpAck`); `period close/open`.
  - File: `src/MiniMes.MockErp/*`, `tests/MiniMes.UnitTests/Architecture/DependencyTests.cs`.
  - Kiểm tra: chạy tay `order PCB-A 200 L1` → message hiện trong queue `mes.erp-in` (management UI, "Get messages"); publish tay 1 confirmation vào `erp.mes-in` 2 lần cùng `MessageId` → `stock` chỉ tăng 1 lần, ACK gửi 2 lần.
  - Đã làm (25/11/2026): D1 (`RabbitMQ.Client` 7.3.0) và D3 (project `MiniMes.MockErp`) được duyệt khi user yêu cầu làm bước 3; CLAUDE.md mục 3–4 đã cập nhật (package, project, chiều phụ thuộc, UnitTests → MockErp); `DependencyTests` thêm luật MockErp → Contracts; CI build MockErp. Project: `Store/ErpStore.cs` (SQLite, bảng `Orders`, `OutMessages` (message đã gửi MES, để `resend` gửi lại đúng bản cũ), `ProcessedMessages`, `Stock`, `Settings` (số lệnh tiếp theo từ `1000001`, kỳ kế toán); số thập phân và ngày lưu dạng text bất biến văn hóa để 12.5 g không thành 12.4999; mỗi thao tác là một session = transaction **IMMEDIATE**), `ErpProcessor.cs` (quy tắc mục 2.5: đã ghi sổ → trả lại `Accepted` "Already booked."; kỳ khóa → `Rejected PERIOD_CLOSED`, không nhớ ID; lệnh lạ → `Rejected ORDER_NOT_FOUND`; GI trừ tồn theo lot (cho âm, ERP giả không nhập NVL); confirmation nhập kho thành phẩm theo lot = WoNo (như auto-GR mvt 101) và đóng lệnh; `ErpAck Rejected` của MES ghi chú vào lệnh, lệnh bị từ chối → `RejectedByMes`), `ErpOrders.cs` (order/cancel/resend/resend-new/period; message lưu **trước** khi publish, broker tắt thì lệnh vẫn có và `resend` gửi đúng bản đó), `ErpInboundService.cs` (+ `ErpMessageHandler`: đọc envelope, xử lý, publish ACK nghiệp vụ, trả ack/drop), `RabbitMq/RabbitMqBus.cs` (đợi broker, automatic recovery, kênh publish có publisher confirm + `mandatory`, kênh consume manual ack + `BasicQos(10)`, lỗi xử lý → nack requeue), `CommandLoop.cs`, `Program.cs` (mật khẩu RabbitMQ qua user-secrets `minimes-mockerp` hoặc biến môi trường `RabbitMq__Password`; thiếu thì dừng với hướng dẫn). **Ba quyết định (ghi ở 2.1, 2.5, `docs/erp-interface.md`):** (1) **cả hai bên khai báo toàn bộ topology** thay vì chỉ bên nhận: exchange không có queue bind sẽ bỏ message, nên lệnh MockErp gửi khi MES chưa từng chạy sẽ mất; tham số queue để chung trong `ErpTopology.Bindings` (khác tham số → `PRECONDITION_FAILED`). (2) **publish ACK nghiệp vụ trước khi ack broker** (mục 2.5 ban đầu ghi ngược lại). (3) Không kiểm tra dữ liệu khi tạo lệnh (`order PCB-A 12.5 L1`, line lạ…) để có dữ liệu bẩn thử validation của MES ở bước 4. **Phát hiện bằng đột biến:** đổi transaction sang `deferred: true` thì test "cùng message 4 lần cùng lúc" đỏ 3/3 với `SQLite Error 5: database is locked` (hai transaction cùng đọc rồi cùng xin quyền ghi): IMMEDIATE lấy khóa ghi từ đầu nên không có cửa sổ đó. **Chạy thật** (RabbitMQ 4.4.1 trong compose): `order PCB-A 200 L1` + `resend 1000001` → `mes.erp-in` có 2 message cùng `message_id`, `delivery_mode = 2`, queue có tham số dead-letter (RabbitMQ 4 tự thêm `x-queue-type: classic`); publish tay 2 lần cùng một `ProductionConfirmation` vào `mes.out` → log "Booked" rồi "already booked", `stock` PCB-A/WO-2611-00061 = 197 (một lần), lệnh `Confirmed yield 197 scrap 3`, `mes.erp-ack` có 2 ACK `Accepted` (lần hai "Already booked."). Đã xóa message thử khỏi hai queue. Test: unit `Erp/MockErpTests.cs` (19: tạo lệnh + số lệnh + dữ liệu bẩn đi nguyên; broker tắt → lưu, `resend` cùng ID; `resend-new` ID mới; hủy + không hủy được lệnh đã confirm/không có; confirmation nhập kho và đóng lệnh; GI trừ đúng 12.5; cùng message 2 lần → ghi 1 lần; 4 lần cùng lúc → ghi 1 lần; khởi động lại vẫn nhớ; kỳ khóa → từ chối, mở kỳ + gửi lại → ghi sổ; lệnh lạ; MES từ chối lệnh/từ chối hủy; delivery được trả lời trước khi ack; gửi ACK lỗi → giao lại ghi 1 lần; 3 delivery hỏng/sai chiều bị bỏ; lệnh console). Toàn bộ 1328 unit xanh.

- [x] **Bước 4 — Chiều xuống trong MES (3,5 giờ)**
  - Việc cần làm: `RabbitMqConnection` (singleton, reconnect bằng Polly, log trạng thái); `ErpInboundConsumer` (`BackgroundService`, manual ack, `BasicQos(10)`, phân loại kết quả mục 2.2); use case `ImportProductionOrder` + `ProductionOrderValidator` (I4) dùng lại logic tạo WO của M2 (thêm `WorkOrder.CreateFromErp(..., externalRef)` hoặc tham số `externalRef` cho `Create`); `CancelProductionOrder` (I7, dùng `WorkOrder.Cancel` + hủy serial như handler M2); ACK nghiệp vụ về ERP qua Outbox; chỉ đăng ký khi `Erp:Enabled`.
  - File: `src/MiniMes.Infrastructure/Integration/*`, `src/MiniMes.Application/Integration/ImportProductionOrder.cs`, `CancelProductionOrder.cs`, `ProductionOrderValidator.cs`.
  - Kiểm tra: unit test validator bảng (≥ 10 case: mỗi mã lỗi một case, số lượng 0, số lượng lẻ 12.5, ngày kết thúc trước ngày bắt đầu, nhiều lỗi cùng lúc trả đủ). Integration (DB thật, gọi thẳng use case, chưa cần broker): lệnh đúng → WO Draft có `ExternalRef`, Inbox `Processed`; cùng `MessageId` lần 2 → `Duplicate`, vẫn 1 WO; `MessageId` mới cùng số lệnh → không thêm WO (I3), Inbox `Failed ORDER_ALREADY_EXISTS`; item lạ → 0 WO, Inbox `Failed`, 1 Outbox `ErpAck Rejected`; cancel WO Draft → `Cancelled`; cancel WO có sản lượng → `Rejected CANNOT_CANCEL`, WO không đổi.
  - Đã làm (25/11/2026): **Application** `Integration/ProductionOrderRules.cs` (hàm thuần: handler gom `ErpOrderFacts` từ DB (item, BOM/routing approved đang hiệu lực theo đúng `EffectiveAt` của Release M2, line, WO hiệu lực cùng số lệnh), hàm trả **mọi** lỗi một lượt; `MaxQty` = `WorkOrderRules.MaxPlannedQty` của M2; priority ngoài 1–9 → 5, không từ chối), `Integration/ReceiveErpMessage.cs` (`ReceiveErpMessageCommand` qua MediatR: loại/phiên bản lạ → `Unsupported`; insert Inbox + `SaveChanges` riêng trước, `ConflictException` = `Duplicate`; rồi `ErpOrderImporter` trong cùng transaction), `ErpOrderImporter` (dùng chung cho Reprocess ở bước 8: lệnh → WO Draft qua `WorkOrder.Create(..., externalRef)`, số WO từ SEQUENCE + ngày nhà máy như M2, `RequireFai` mặc định; hủy → `CancelWithSerialsAsync`; từ chối → Inbox `Failed` (mã = lỗi đầu, text = `CODE: …; CODE: …`) + Outbox `ErpAck Rejected` với `AggregateKey` = số lệnh ERP). M2: logic hủy của `CancelWorkOrderHandler` tách thành `WorkOrderCancellation.CancelWithSerialsAsync` (R7 + R8) để Planner và ERP hủy cùng một cách. **Infrastructure** (`RabbitMQ.Client` 7.3.0): `Integration/RabbitMqConnection.cs` (một connection, automatic recovery; lần kết nối đầu đợi broker bằng **`RetryBackoff` của bước 2** thay cho Polly như bảng bước 4 ghi: không thêm package vào Infrastructure, cùng một luật chờ cho cả kết nối và outbox; khai báo toàn bộ topology như MockErp), `Integration/ErpInboundConsumer.cs` (`ErpDeliveryHandler` không dính kiểu RabbitMQ: envelope hỏng / `Unsupported` → `DeadLetter`, còn lại → `Ack`; lỗi kỹ thuật thử lại 2 lần (1 s, 2 s), mỗi lần một DI scope mới, rồi `Requeue`; `ErpInboundConsumer` biến kết quả thành ack/nack, prefetch 10, sai mật khẩu/cấu hình → log lỗi, API vẫn chạy). Đăng ký: `ErpDeliveryHandler` luôn có (test dùng), connection + consumer chỉ khi `Erp:Enabled`. Mật khẩu API: user-secrets `Erp:RabbitMq:Password`. Contracts: `ErpEnvelope.TryParse` dùng chung (MockErp bỏ bản riêng); **thêm 2 mã** `INVALID_ORDER_NO` (số lệnh trống/dài > 50) và `ITEM_NOT_PRODUCIBLE` (item là NVL Raw; M2 cũng chặn tạo WO cho Raw), ghi vào `docs/erp-interface.md` cùng ghi chú "báo mọi lỗi một lượt". Audit: WO tạo từ ERP có `CreatedBy = system` (consumer không có người dùng HTTP). **Phát hiện bằng đột biến:** bỏ lần thử lại trong handler (`RetryDelays = []`) thì test "hai ID cho một lệnh cùng lúc" đỏ với `Requeue`: race qua bước đọc "đã có WO chưa?" xảy ra thật, unique có lọc chặn WO thứ hai (409), lần thử lại thấy `ORDER_ALREADY_EXISTS`. **Chạy thật** (API `Erp__Enabled=true` + MockErp, RabbitMQ 4.4.1): `order PCB-A 200 L1` → `WO-2611-00151` Draft, `ExternalRef 1000001`; `order PCB-B 150 L1 EA` → từ chối `NO_APPROVED_BOM; NO_APPROVED_ROUTING; UOM_MISMATCH` (PCB-B trong DB dev chưa có BOM/routing approved, đơn vị `pcs`); `resend 1000001` → "already received: skipped", không thêm dòng Inbox; `resend-new 1000001` → `ORDER_ALREADY_EXISTS`; DB: 1 WO, 3 Inbox, 2 Outbox `ErpAck` `Pending` (chờ bước 6); `mes.erp-in` và DLQ trống. DB dev giữ lại các dòng này. Test: unit `Erp/ProductionOrderRulesTests.cs` (26: lệnh đúng, đơn vị khác hoa thường/khoảng trắng, 16 case mỗi lỗi một mã, 10.000 vẫn được, NVL không kèm lỗi BOM/routing, trường thiếu từ JSON, mọi lỗi một lượt, priority 4); integration `Erp/ErpInboundTests.cs` (10: lệnh đúng → Draft + Inbox `Processed` + không ACK; cùng message 2 lần; cùng lệnh ID mới; hai ID cùng lúc ×5; lệnh sai nhiều lỗi → không WO, text đủ, Outbox `Pending`; item lạ; hủy Draft (+ lệnh cùng số được gửi lại sau khi hủy); không hủy được WO Completed; hủy lệnh MES không có; 4 loại message hỏng/sai chiều/phiên bản 2 → `DeadLetter`, không lưu). Toàn bộ 1354 unit + 490 integration xanh.

- [x] **Bước 5 — Chiều lên: ghi Outbox khi WO Completed (2 giờ)**
  - Việc cần làm: notification `WorkOrderCompleted(WoId, QtyGood)` phát từ `ScanExecutor` (sau `TryAutoComplete` trả `true`) và từ handler Complete tay, trong transaction hiện có; handler `EnqueueErpMessages` mục 2.3 (GI gom từ `SerialComponent` join `MaterialLot`, `Item` để lấy mã và UoM; scrap = serial `Scrapped`).
  - File: `src/MiniMes.Application/Integration/EnqueueErpMessages.cs`, sửa `ScanExecutor.cs`, `WorkOrderTransitions.cs`.
  - Kiểm tra: integration: WO 10 serial có `ExternalRef`, 8 OK + 2 scrap, Complete tay có lý do → đúng 2 dòng Outbox, GI đúng tổng theo lot (so với `SerialComponent`), confirmation 8/2; WO tự complete ở scan cuối → 2 dòng; WO không có `ExternalRef` → 0 dòng; `Erp:Enabled = false` → 0 dòng; **rollback**: giả lập lỗi sau khi ghi Outbox (handler test ném lỗi) → WO vẫn InProgress và 0 dòng Outbox. Toàn bộ test M2/M3/M6 vẫn xanh.
  - Đã làm (25/11/2026): `Planning/WorkOrderTransitions.cs`: notification `WorkOrderCompleted(WoId, QtyGood, At)`; `CompleteWorkOrderHandler` không dùng `Transition.RunAsync` nữa mà tự làm: load, RowVersion, `Complete`, **phát sự kiện trước `SaveChanges`**, rồi một `SaveChanges` lưu cả trạng thái WO lẫn dòng Outbox. `Execution/ScanExecutor.cs`: ghi nhớ `TryAutoComplete` thành công, phát `WorkOrderCompleted` **sau** `SerialScannedOk` (xem 2.3) rồi `SaveChanges`, trong transaction của scan. `Integration/EnqueueErpMessages.cs`: tắt cờ hoặc WO không có `ExternalRef` → không làm gì; scrap = số serial `Scrapped`; GI = `SUM(SerialComponent.Qty)` theo (mã item, số lot, UoM) của mọi serial của WO (kể cả board đã scrap và linh kiện thay ở Repair), sắp theo mã rồi lot; số lượng **chuẩn hóa** (SQL `SUM` trên `decimal(28,9)` trả `12.000000`, JSON gửi ERP là `12`); thêm GI trước, confirmation sau, không tự `SaveChanges`. Test: `ApiFactory` thêm `CompletionFault` (handler thứ hai của `WorkOrderCompleted`, ném lỗi theo WO) như `ConsumptionFault` của M6; host test vẫn `Erp:Enabled = false`, lớp test bật/tắt `ErpOptions.Enabled` cho từng test như `ConsumptionTests` làm với cổng vật tư. WO trong test tiêu hao tụ ở SMT (4/board) **và MCU ở bước cuối ASSY** (1/board) để lộ lỗi thứ tự. **Phát hiện bằng đột biến:** phát sự kiện ngay chỗ `TryAutoComplete` → test đỏ, GI có MCU = 2 thay vì 3. Integration `Erp/ErpOutboundTests.cs` (6: scan cuối tự hoàn thành → GI rồi confirmation theo `Id`, `Pending`, GI 12 tụ + 3 MCU, JSON `"qty":12`, confirmation 3/0; Supervisor hoàn thành thiếu (2 tốt, 2 scrap, một board scrap sau SMT) → GI tụ 12 (gồm board scrap), MCU 2, confirmation 2/2; WO không từ ERP → 0 dòng; cờ tắt → 0 dòng; lỗi sau khi thêm Outbox ở Complete tay → 500, WO `InProgress`, 0 dòng, hoàn thành lại được; cùng lỗi ở đường tự động → scan cuối 500 và rollback (chỉ còn scan SMT), scan lại thì hoàn thành và có 2 dòng). Kiểm tra spec ghi "10 serial, 8 OK + 2 scrap" làm với 4 serial (2 OK + 2 scrap) cho nhanh, cùng ý. Toàn bộ 1354 unit + 496 integration xanh.

- [x] **Bước 6 — Outbox dispatcher và ACK consumer (3 giờ)**
  - Việc cần làm: `OutboxDispatcher` mục 2.4 (publisher confirm, thứ tự theo WO, backoff từ Domain, `TimeProvider`); `ErpAckConsumer`; log Serilog có `{MessageId}`, `{WoNo}`; số liệu health (đếm, tuổi Pending cũ nhất).
  - File: `src/MiniMes.Infrastructure/Integration/OutboxDispatcher.cs`, `ErpAckConsumer.cs`.
  - Kiểm tra: unit/integration với publisher giả (interface `IErpPublisher`): lỗi publish → `Attempts` tăng, `NextAttemptAt` đúng bảng backoff (`FakeTimeProvider`); 10 lần lỗi → `Failed`; GI của WO `Failed` thì confirmation cùng WO không được gửi, WO khác vẫn đi; ACK Accepted/Rejected cập nhật đúng dòng; ACK cho `MessageId` không tồn tại → log cảnh báo, không lỗi.
  - Đã làm (26/11/2026): **Application** `Integration/OutboxDispatch.cs`: `IErpPublisher` (chỉ trả về khi broker xác nhận) và `OutboxDispatchService.DispatchDueAsync` (một lượt: 20 dòng `Pending` đến hạn theo `Id`; I11 tính trong bộ nhớ: dòng phải chờ khi cùng WO còn dòng `Id` nhỏ hơn chưa đi (`Pending`, hoặc `Failed` chưa Resolve) và chưa được gửi **trong chính lượt này**, nên GI rồi confirmation của một WO đi chung một lượt; WO đã có dòng lỗi trong lượt thì các dòng sau của nó dừng; lỗi → `RecordFailedAttempt` với `RetryBackoff.Next(Attempts + 1, jitter)`; lưu sau **từng** dòng; `ConflictException` (người Resend/Resolve, hoặc ERP trả lời trước khi lưu `Sent`) → dừng lượt, lượt sau đọc lại; envelope dựng lại từ dòng với đúng `MessageId` và `OccurredAt = CreatedAt`). `Integration/ApplyErpAck.cs`: `ApplyErpAckCommand` (Accepted → `Acknowledge`, Rejected → `Reject` (mã trống → `UNSPECIFIED`); không tìm thấy dòng hoặc không đổi gì → `AnswerIgnored` + log, không ném lỗi để khỏi requeue mãi; result lạ/payload hỏng → `Unsupported` → DLQ). `Integration/IntegrationHealth.cs`: `GetIntegrationHealthQuery` + `IErpBrokerStatus`; `Contracts/Integration/IntegrationHealthDto` (số `Pending`, `Failed`/`Rejected`/Inbox `Failed` chưa Resolve, tuổi `Pending` cũ nhất, cờ cảnh báo theo `PendingAlertMinutes`); controller để bước 8. **Infrastructure** `Integration/OutboxDispatcher.cs`: `RabbitMqErpPublisher` (một channel có publisher confirm + `mandatory`, tạo lại khi channel đóng; **không chờ kết nối**: chưa nối được broker thì ném lỗi ngay để dòng ghi một lần thử thất bại, thay vì treo trong vòng kết nối; timeout xác nhận 10 s), `OutboxDispatcher` (`PeriodicTimer` theo `DispatchIntervalSeconds` + `TimeProvider`, mỗi lượt một DI scope, lượt đầy 20 dòng thì chạy tiếp ngay), `NoErpBroker` khi tắt interface. Consumer nghe thêm `mes.erp-ack` trên cùng channel; `ErpDeliveryHandler` chọn `ApplyErpAckCommand` hay `ReceiveErpMessageCommand` theo `MessageType`. `RabbitMqConnection` thêm `Current` (không chờ) và cài `IErpBrokerStatus`. Đăng ký DI khi `Erp:Enabled`. **Không cần `ErpAckConsumer` riêng** như bảng bước ghi: một consumer, hai queue. **Phát hiện khi chạy thật:** (1) ghi chú bên MockErp lặp mã (`ORDER_ALREADY_EXISTS: ORDER_ALREADY_EXISTS: …`) vì text của MES đã có dạng `CODE: …` → MockErp chỉ thêm mã khi text chưa bắt đầu bằng mã (+1 unit test); (2) script thử đổi trạng thái WO bằng `sqlcmd` không có hiệu lực vì filtered index mới trên `WorkOrders` (bước 2) cần `QUOTED_IDENTIFIER ON` → `sqlcmd -I`, ghi vào `docs/incidents.md`. **Đột biến:** bỏ điều kiện "còn dòng trước chưa đi" → 2 test đỏ (backoff, hết lần thử). **Chạy thật** (API `Erp__Enabled=true` + MockErp, RabbitMQ 4.4.1): khởi động là gửi ngay 2 `ErpAck` còn `Pending` từ bước 4, MockErp ghi chú vào lệnh 1000001/1000002; lệnh 1000003, 1000004 → WO Draft; kỳ khóa + Complete WO của 1000003 (đổi tắt sang `InProgress` bằng SQL, Complete qua API) → MockErp từ chối GI và confirmation `PERIOD_CLOSED` → Outbox `Rejected`; mở kỳ + Complete WO của 1000004 → MockErp ghi sổ (lệnh `Confirmed`, tồn kho dòng `WO-2611-00202`) → Outbox `Acknowledged`. DB dev và sổ MockErp giữ lại các dòng này (2 dòng `Rejected` chờ Resend ở bước 8). Test: integration `Erp/OutboxDispatchTests.cs` (9; mỗi test trước tiên đẩy `NextAttemptAt` của các dòng `Pending` của test khác ra năm 9999 vì Outbox dùng chung: gửi theo thứ tự với đúng ID/thời điểm và không gửi lại `Sent`; backoff 5 s rồi 10 s, chưa đến hạn thì không thử (confirmation chờ sau GI); 10 lần lỗi → `Failed`, confirmation vẫn chờ; WO kẹt không giữ WO khác; Resolve GI thì confirmation đi; ERP chấp nhận/từ chối cập nhật đúng dòng; trả lời trước khi lưu `Sent` vẫn giữ; trả lời muộn/lạ không đổi gì và không lỗi, result lạ → DLQ; health đếm và cảnh báo tuổi `Pending`), unit `MockErpTests` +1. Toàn bộ 1355 unit + 505 integration xanh.

- [x] **Bước 7 — Integration test đầu–cuối với RabbitMQ thật (2,5 giờ)**
  - Việc cần làm: fixture Testcontainers RabbitMQ (+ SQL Server có sẵn); MockErp chạy trong test (tham chiếu bằng extern alias như MachineSimulator ở M4b) hoặc một consumer giả trong test đóng vai ERP; CI chạy được trên `ubuntu-latest`.
  - File: `tests/MiniMes.IntegrationTests/Integration/ErpRoundTripTests.cs`.
  - Kiểm tra (đây là **DoD chính**): (a) MockErp tạo lệnh → WO Draft xuất hiện trong ≤ 5 s; (b) **dừng container RabbitMQ**, complete WO, đợi 10 s, **bật lại** → MockErp nhận GI + confirmation **đúng 1 lần mỗi loại**, Outbox `Acknowledged`; (c) kill dispatcher sau publish trước khi ghi `Sent` (giả lập bằng publisher ném lỗi sau khi đã gửi) → message gửi 2 lần, `stock` chỉ tăng 1 lần; (d) message JSON hỏng → vào `mes.erp-in.dlq`, consumer vẫn chạy message sau; (e) `period close` → `Rejected PERIOD_CLOSED` → `period open` + Resend → `Acknowledged`.
  - Đã làm (26/11/2026): D2 được duyệt khi user yêu cầu làm bước 7 (`Testcontainers.RabbitMq` 4.16.0, cùng bản `Testcontainers.MsSql`). IntegrationTests tham chiếu MockErp bằng extern alias `mockerp` (như M4b); CLAUDE.md mục 4 đã ghi. `Erp/ErpFixture.cs`: SQL Server riêng + RabbitMQ `rabbitmq:4-management` với **cổng host cố định chọn lúc chạy** (Testcontainers đổi cổng ngẫu nhiên khi dừng/bật lại, cùng lý do `MosquittoFixture` M4) + API bật interface + **MockErp thật trong process** (sổ SQLite tạm, `ErpProcessor`, `RabbitMqBus`, `ErpOrders`); bọc handler của MockErp để đếm **số lần mỗi message tới ERP**, nhờ đó "ghi sổ một lần" có nghĩa khi message tới hai lần. Collection `Erp` chạy riêng (`DisableParallelization`) như collection `Mqtt`. `ApiFactory`: tham số `ErpBroker` (bật interface, trỏ tới container, `DispatchIntervalSeconds = 1`); **mọi factory đều đặt `Erp__Enabled`**, kể cả `false`, vì biến môi trường dùng chung cả process (host ERP đặt `true` sẽ lọt sang host dựng sau); `PublishFault` + `CrashAfterPublish` bọc publisher thật để "chết" ngay sau khi broker xác nhận. Đường hoàn thành WO trong test: lệnh từ MockErp → Draft → Release qua API → `Start` + đặt `QtyGood` bước cuối trong DB (scan đã test ở M3/M5) → Supervisor Complete qua API, nên yield = số đặt và tồn kho bên ERP kiểm được "một lần". Test `Erp/ErpEndToEndTests.cs` (6): (a) Draft WO trong < 5 s, GI + confirmation `Acknowledged`, mỗi message tới ERP đúng 1 lần, tồn kho +2, lệnh ERP `Confirmed 2/0`; (b) **dừng container RabbitMQ**, Complete vẫn 200, dòng Outbox `Pending` có `Attempts > 0` và `LastError`, đợi 10 s, bật lại → cả hai `Acknowledged` (chờ tối đa 120 s), mỗi message 1 lần, tồn kho +1; (c) publish lại confirmation cùng `MessageId` qua publisher thật → tới ERP 2 lần, tồn kho vẫn +2, dòng vẫn `Acknowledged`; (c') chết ngay sau publish GI → kết thúc `Acknowledged`, tồn kho +2, GI tới ERP 1–2 lần. **Phát hiện:** kịch bản (c') của bảng bước ghi "message gửi 2 lần" thường **không** xảy ra: ERP trả lời trong vài ms, ACK `Accepted` đến khi dòng còn `Pending` và được nhận (quy tắc bước 2: trả lời có thể đến trước `Sent`), nên dispatcher không gửi lại; gửi lại chỉ xảy ra khi lượt sau của dispatcher chạy trước khi ACK được đọc. Test vì vậy kiểm **trạng thái cuối** (đúng với mọi thứ tự) và có test (c) riêng ép gửi trùng thật; (d) message không phải envelope publish thẳng vào `erp.out` → `mes.erp-in.dlq` tăng 1, lệnh tiếp theo vẫn thành WO; (e) kỳ khóa → cả hai `Rejected PERIOD_CLOSED`, tồn kho 0 → mở kỳ, Resend (gọi `OutboxMessage.Resend` trong DB, nút ở bước 8) → `Acknowledged`, mỗi message tới ERP 2 lần (một lần bị từ chối, một lần ghi sổ), tồn kho +2. Chạy riêng 4 lần liên tiếp đều xanh (27–52 s). Toàn bộ 1355 unit + 511 integration xanh.

- [x] **Bước 8 — Interface Monitor: API + WPF (2,5 giờ)**
  - Việc cần làm: `IntegrationController` + query/command mục 2.6 (Reprocess chạy lại đúng use case bước 4 từ payload đã lưu; tất cả có audit + lý do); `InterfaceMonitorViewModel` trong Client.Core, `InterfaceMonitorView` trong BackOffice; chuỗi `Integration_*` trong `Strings.resx`.
  - File: `src/MiniMes.Api/Controllers/IntegrationController.cs`, `src/MiniMes.Application/Integration/Monitor*.cs`, `src/MiniMes.Contracts/Integration/*`, `src/MiniMes.Client.Core/ViewModels/Integration/*`, `src/MiniMes.BackOffice.Wpf/Views/InterfaceMonitorView.xaml`.
  - Kiểm tra: integration API (Reprocess sau khi import item → WO được tạo, Inbox `Processed`; Reprocess dòng `Processed` → 422; Resend/Resolve thiếu lý do → 400; Planner gọi Resend → 403; reconciliation trả đúng WO chưa ACK); unit test ViewModel (lọc, chọn dòng hiện payload, nút theo quyền và trạng thái). Chạy thật kịch bản 1.3 từ 07:30 đến 09:00 trên UI, chụp ảnh `docs/images/m8-*.png`.
  - Đã làm (26/11/2026): **Application** `Integration/InterfaceMonitor.cs`: danh sách Inbox/Outbox (lọc `All`, `NeedsAttention` (Failed/Rejected chưa Resolve) hoặc tên trạng thái, sai → 400; tìm theo số lệnh/WO bằng `LIKE` trên payload và khóa; 200 dòng mới nhất; số lệnh ERP của Inbox đọc từ payload), payload in đẹp, `ReprocessInboxMessageCommand` (**dùng lại `ErpOrderImporter` của bước 4** trên payload đã lưu, trong transaction; thất bại lần nữa thì vẫn `Failed` với lỗi mới và thêm một `ErpAck` từ chối), `ResendOutboxMessageCommand`, `ResolveInterfaceMessageCommand` (ID tự biết là Inbox hay Outbox); lý do bắt buộc ≤ 500 (400), sai trạng thái → `DomainException` (422), không thấy → 404; người làm = `ICurrentUser`, audit qua 4 cột `LastManual*` (bước 2). `GetReconciliationQuery`: WO có `ExternalRef`, `Completed`/`Closed` trong khoảng (mặc định 7 ngày), mà GI hoặc confirmation chưa `Acknowledged` và chưa Resolve; không có dòng nào → `Missing` (hoàn thành lúc tắt interface). **API** `IntegrationController` (`/api/integration/*` như bảng 2.6): đọc cho Admin, Planner, Supervisor; Reprocess/Resend/Resolve chỉ Admin. Contracts: `InboxMessageDto`, `OutboxMessageDto`, `InterfaceMessagePayloadDto`, `InterfaceActionRequest`, `ReconciliationRowDto`, `InterfaceMonitorFilters`. **Client.Core** `Api/IntegrationApi.cs` (+ overload `ApiClient.PostAsync<TRequest>` cho POST có body trả 204), `ViewModels/Integration/InterfaceMonitorViewModel.cs` (3 tab, thanh health xanh/cam (`PendingAlert`)/đỏ (broker mất kết nối), giờ hiển thị theo giờ máy trạm như Receiving M6, chọn dòng → tải payload + lỗi + lần thao tác tay gần nhất, lý do bắt buộc trước khi gọi API, sau thao tác tải lại và chọn lại đúng message; đối soát theo ngày nhà máy đổi sang khoảng UTC). **BackOffice** `Views/Integration/InterfaceMonitorView.xaml` + menu "ERP interface"; vùng thao tác chỉ hiện với Admin, người khác thấy dòng "Only Admin (IT MES) can act on messages." Chuỗi `Menu_Interfaces`, `Integration_*` trong `Strings.resx`. **Không làm** tự làm mới bằng SignalR (2.6 cho phép chọn): nút Refresh. **Kiểm tra spec "Reprocess sau khi import item"** làm bằng nguyên nhân khác cô lập được trong DB test dùng chung: lệnh bị `ORDER_ALREADY_EXISTS` → hủy WO cũ → Reprocess tạo WO mới; kịch bản "sửa master data rồi Reprocess" làm ở phần chạy thật. **Phát hiện khi chạy thật:** lưới hiện đúng nhưng UI Automation thấy dòng rỗng sau khi lọc lại, vì kiểu dòng là `record`: WPF dùng lại automation peer của một dòng cũ bằng giá trị (chưa từng được dựng ô) → đổi 3 kiểu dòng thành `class`; ghi `docs/incidents.md`. **Chạy thật** (API `Erp__Enabled=true`, MockErp, BackOffice điều khiển bằng UI Automation, chỉ dùng pattern, ảnh bằng `PrintWindow` của cửa sổ app): MockErp `order PCB-B 50 L1` → từ chối `NO_APPROVED_BOM; NO_APPROVED_ROUTING` (BOM v1 và routing v1 của PCB-B trong DB dev đang Draft) → màn hình `NeedsAttention` hiện lệnh 1000005 với lỗi và payload (`m8-inbound-failed.png`) → approve BOM 1002 và routing 3 qua API (vai kỹ sư; **DB dev: PCB-B giờ có BOM/routing approved**) → Reprocess với lý do → `Processed`, `WO-2611-00251`, dòng "Reprocess by admin … approved by engineering" (`m8-reprocess.png`); bản gửi trùng của lệnh 1000001 → Mark resolved (`m8-resolved.png`); tab Đối soát hiện `WO-2611-00201` GI/confirmation `Rejected PERIOD_CLOSED` từ bước 6 (`m8-reconciliation-before.png`, `m8-outbound-rejected.png`) → Resend cả hai → MockErp ghi sổ → `Acknowledged` (`m8-outbound-acknowledged.png`), đối soát "MES and ERP agree" (`m8-reconciliation-after.png`); đăng nhập `planner01`: thấy payload, không có nút (`m8-planner-readonly.png`). Còn lại một lệnh lỗi (1000002, đơn vị `EA`) để làm ví dụ. Test: integration `Erp/InterfaceMonitorApiTests.cs` (11: Reprocess khi chưa sửa → vẫn `Failed` (lần 2), sửa → `Processed` lần 3, WO Draft, audit; Reprocess dòng `Processed` → 422; Resend `Rejected` → `Pending`, lần hai 422; Resolve → rời `NeedsAttention`, tìm theo số lệnh; 3 thao tác thiếu lý do → 400, ID lạ → 404; Planner đọc được, Resend → 403, QC đọc → 403, lọc sai → 400; payload in đẹp, 404; đối soát: đã ghi sổ không hiện, `Rejected` hiện kèm mã, chưa gửi → `Missing`; health khi tắt interface), unit `Client/InterfaceMonitorViewModelTests.cs` (11: mở tab Inbound + health + giờ nhà máy; health đỏ/cam; lọc/tìm/đổi tab gọi API đúng tham số; chọn dòng lỗi hiện lý do + payload + nút; Planner/Supervisor không có nút; thiếu lý do không gọi API; Reprocess gửi lý do đã trim, hiện trạng thái mới; Resend từ tab Outbound; API từ chối giữ lý do; đối soát đổi ngày nhà máy sang UTC và báo "agree"). Toàn bộ 1366 unit + 522 integration xanh.

- [x] **Bước 9 — Tài liệu (0,5 giờ)**
  - Việc cần làm: ADR-011 trong `ARCHITECTURE.md` (outbox/inbox, ACK nghiệp vụ, vì sao RabbitMQ chứ không gọi API ERP trực tiếp); thêm sự cố vào `docs/incidents.md` nếu gặp; README: cách bật profile `erp`, chạy MockErp; cập nhật `spec-v2.md` B11.
  - Kiểm tra: clone sạch, `docker compose --profile erp up -d`, chạy API + MockErp, kịch bản `order` → Release → chạy → `stock` tăng, theo README không cần hỏi thêm.
  - Đã làm (26/11/2026): ADR-011 trong `ARCHITECTURE.md` (RabbitMQ thay vì gọi API ERP, Transactional Outbox, Inbox + unique `ExternalRef`, ACK nghiệp vụ, lỗi kỹ thuật/lỗi dữ liệu hai đường, thứ tự theo WO, Monitor; phương án đã loại; giới hạn). README: trạng thái M8, sơ đồ kiến trúc có MockErp, mục **ERP integration (M8)** (sơ đồ queue, bật profile `erp`, user-secrets cho API và MockErp, chạy API với `--Erp:Enabled=true`, bảng lệnh MockErp, kịch bản lệnh → sản lượng, Interface Monitor, bảng API, test đầu-cuối), cấu trúc repo, chạy test, 3 dòng "Gặp lỗi khi chạy". `spec-v2.md` B11: M8 xong. `docs/incidents.md`: không có sự cố mới ở bước này. **Kiểm tra clone sạch** (clone vào thư mục tạm, `.env` như bước 1 README, volume Docker mới nên DB trống thật; stack của repo chính tạm `down`, giữ volume, bật lại sau): `docker compose --profile erp up -d` → 3 container healthy; `dotnet build`, `dotnet ef database update`; API `--Erp:Enabled=true` log "ERP interface connected to RabbitMQ"; MockErp `order PCB-A 3 L1` → `WO-2611-00001` Draft, Inbox `Processed`; Planner Release (3 serial, FAI `Pending`); board mẫu scan qua 4 trạm (API của kiosk); Supervisor Complete có lý do → GI + confirmation `Acknowledged`, MockErp `orders` = `Confirmed yield 1 scrap 0`, `stock` PCB-A lot `WO-2611-00001` = 1. **Hai chỗ README ban đầu viết sai, phát hiện nhờ chạy theo đúng chữ:** (1) simulator `--auto-operator` bỏ qua WO đang chờ FAI, board mẫu phải scan ở Kiosk; (2) tắt cổng vật tư (`Material:EnforceLoadedMaterial=false`) thì phiếu FAI đỏ mục `BomMatch` nên QC không Pass được, nên lối tắt đó chỉ dẫn tới "Complete sớm", không tới chạy cả lô. README đã sửa: chạy cả lô cần đủ điều kiện như kịch bản demo; đường ngắn để thử interface là tắt cổng vật tư + scan board mẫu + Supervisor Complete. User-secrets RabbitMQ của máy dev đã có sẵn (gắn theo `UserSecretsId`, dùng chung mọi bản clone trên máy), nên bước 2 của README không được thử lại từ đầu.

### Nếu bị kẹt

| Triệu chứng | Kiểm tra |
| --- | --- |
| Consumer không nhận gì | Queue đã bind đúng exchange/routing key chưa (management UI → Exchanges → Bindings)? Consumer khai báo queue khác tên? `Erp:Enabled` có bật? |
| Message biến mất khi restart broker | Queue `durable`? Message `Persistent = true`? |
| Message lặp vô hạn, CPU cao | Đang `BasicNack(requeue: true)` cho lỗi dữ liệu → chuyển thành lưu `Failed` + ack, hoặc DLQ |
| `BasicPublishAsync` không bao giờ lỗi dù broker tắt | Chưa bật publisher confirm trong `CreateChannelOptions` |
| Test "đúng 1 lần" lúc xanh lúc đỏ | Test đợi bằng `Task.Delay` cố định; đổi sang đợi điều kiện có timeout (poll DB/SQLite mỗi 200 ms, tối đa 30 s) |
| WO Completed nhưng không có Outbox | Notification phát **sau** commit, hoặc handler chạy trong `DbContext` khác; WO không có `ExternalRef`; cờ tắt |
| `ObjectDisposedException` trong consumer | Consumer singleton dùng `DbContext` scoped: tạo scope mới (`IServiceScopeFactory`) cho mỗi message |
| Hai WO cho một lệnh ERP | Filtered unique index thiếu, hoặc lọc sai trạng thái (`Cancelled` lưu dạng chuỗi?) |

---

## 4. Vì sao chọn giải pháp này

| Quyết định | Đã chọn | Phương án khác | Vì sao không chọn | Khi nào nên đổi |
| --- | --- | --- | --- | --- |
| Kênh truyền | RabbitMQ (spec.md M8) | Bảng trung gian trong DB; REST gọi thẳng; file CSV | Bảng trung gian: hai hệ phụ thuộc schema DB của nhau. REST gọi thẳng: ERP chết là MES phải tự lo hàng đợi. File: khó biết đã xử lý chưa | Nhà máy đã có chuẩn (thường là interface table hoặc SAP PI): theo chuẩn đó, giữ nguyên outbox/inbox phía MES |
| Gửi lên | Transactional Outbox trong SQL Server | Gửi ngay sau commit; transaction phân tán (MSDTC) | Gửi sau commit mất message khi process chết; MSDTC không hỗ trợ RabbitMQ, nặng nề | Khi có CDC/Debezium: đọc outbox từ log DB thay vì polling |
| Khử trùng | Inbox với `MessageId` PK + unique `ExternalRef` | Chỉ unique `ExternalRef` | Không phân biệt được "gửi lại" và "ERP tạo trùng"; không có dấu vết message đã nhận để Reprocess | Không nên đổi |
| Xác nhận | ACK nghiệp vụ từ ERP, tách `Sent` / `Acknowledged` | Coi publish thành công là xong | Không biết ERP từ chối (khóa kỳ, sai mã) | Không nên đổi |
| Retry | `NextAttemptAt` lưu DB + backoff hàm thuần; Polly chỉ cho kết nối | Polly retry trong bộ nhớ | Restart mất lịch retry; Monitor không thấy | Không cần đổi |
| Thời điểm gửi | 1 lần khi WO Completed | Confirmation từng phần mỗi ca/giờ | Đơn giản, đủ để kể chuyện; số liệu từng phần cần thêm "delta hay lũy kế" | Lệnh chạy nhiều ngày, ERP cần WIP: gửi confirmation từng phần, **lũy kế** + số thứ tự |
| Tiêu hao | Số thực tế từ `SerialComponent` | Backflush định mức × sản lượng | Lệch khi rework/thay linh kiện | ERP bắt buộc backflush: vẫn gửi chênh lệch (variance) |
| Mã line | ERP gửi đúng `Line.Code` của MES (thỏa thuận trong hợp đồng) | Bảng ánh xạ work center ERP ↔ line MES | Thêm bảng + màn hình cho 2 line demo | Nhiều nhà máy/ERP đặt tên khác: thêm bảng ánh xạ |
| Dispatcher nhiều instance | 1 instance | Claim dòng bằng `UPDLOCK, READPAST` | Dự án chạy 1 API | Scale ngang API |
| Trạng thái WO từ ERP | Luôn Draft, Planner Release | Tự Release | MES phải kiểm tra trước khi line chạy (I5) | Không nên đổi |

**Nói lại được khi phỏng vấn.** Interface MES–ERP có 5 vấn đề: hợp đồng dữ liệu, không mất, không trùng, lỗi nghiệp vụ, giám sát. Dự án giải bằng: (1) tài liệu interface có version và mã lỗi; (2) Transactional Outbox: thay đổi nghiệp vụ và message cùng một transaction, worker gửi lại tới khi broker xác nhận; (3) at-least-once + idempotent receiver ở cả hai phía (Inbox, `ProcessedMessages`), thêm khóa nghiệp vụ unique; (4) phân biệt lỗi kỹ thuật (retry có backoff) và lỗi dữ liệu (lưu lại, người sửa, Reprocess), ACK nghiệp vụ từ ERP; (5) Interface Monitor với tuổi message cũ nhất và đối soát.

---

## 5. Hoàn thành module

### 5.1 Definition of Done

- [x] `order` trong MockErp → WO Draft có `ExternalRef` trong MES; gửi lại cùng/khác `MessageId` không sinh WO thứ hai.
- [x] Lệnh sai (item lạ, UoM sai, line lạ) → không tạo gì, Inbox `Failed` có mã lỗi, ERP nhận ACK `Rejected`; sửa master data → Reprocess tạo được WO.
- [x] WO Completed → GI + confirmation gửi ERP **đúng 1 lần mỗi loại**, kể cả khi RabbitMQ bị tắt giữa chừng (Testcontainers).
- [x] Số gửi lên khớp số thực tế: yield = `QtyGoodLastStep`, scrap = serial `Scrapped`, GI = tổng `SerialComponent` theo lot.
- [x] Khóa kỳ trong MockErp → `Rejected` hiện trên Monitor; mở kỳ + Resend → `Acknowledged`.
- [x] Message hỏng vào DLQ, không chặn message sau.
- [x] `Erp:Enabled = false` → toàn bộ test hiện có xanh, không có dòng Outbox nào.
- [x] Interface Monitor: lọc, xem payload, Reprocess/Resend/Resolve có lý do và audit; health hiện tuổi Pending cũ nhất.
- [x] ADR-011, `docs/erp-interface.md`, README cập nhật.

### 5.2 Tự kiểm tra

1. Vì sao không gọi `BasicPublishAsync` ngay trong handler Complete WO, trước `CommitAsync`?
<details><summary>Gợi ý</summary>Publish rồi commit lỗi → ERP nhận confirmation của WO thật ra chưa Completed. Đổi thứ tự (commit rồi publish) thì process chết giữa hai bước → mất message. Outbox chỉ ghi DB trong transaction, gửi sau, nên cả hai trường hợp đều không xảy ra.</details>

2. "Exactly-once delivery" có tồn tại không? Dự án đảm bảo gì?
<details><summary>Gợi ý</summary>Qua mạng không thể đảm bảo giao đúng 1 lần (ACK có thể mất). Dự án đảm bảo giao ít nhất 1 lần (outbox + retry + publisher confirm + manual ack) và bên nhận idempotent (MessageId), nên **hiệu ứng** là đúng 1 lần.</details>

3. Consumer nhận lệnh có item không tồn tại. Vì sao không `BasicNack(requeue: true)`?
<details><summary>Gợi ý</summary>Lỗi dữ liệu sẽ lặp lại mãi, message quay vòng vô hạn, chặn hàng đợi và làm đầy log. Lưu Inbox Failed + ack broker; người sửa master data rồi Reprocess từ payload đã lưu.</details>

4. Đã có Inbox với `MessageId` rồi, sao còn cần unique `ExternalRef`?
<details><summary>Gợi ý</summary>Inbox chống "cùng message giao lại". Unique ExternalRef chống "ERP gửi cùng lệnh nhưng message khác" (lỗi phía ERP, người dùng bấm gửi 2 lần). Hai lớp chặn hai nguyên nhân khác nhau.</details>

5. `Sent` khác `Acknowledged` thế nào, và vì sao reconciliation chỉ tin `Acknowledged`?
<details><summary>Gợi ý</summary>Sent = broker đã nhận. Acknowledged = ERP đã xử lý và chấp nhận. Giữa hai bước ERP có thể từ chối (khóa kỳ, sai mã) hoặc chưa đọc. Chỉ Acknowledged mới chắc chắn sổ ERP đã có số liệu.</details>

6. Vì sao GI phải gửi trước confirmation của cùng WO, và dispatcher làm thế nào?
<details><summary>Gợi ý</summary>ERP tính giá thành thành phẩm từ NVL đã xuất; nhận GR trước GI thì giá thành tạm sai, có ERP từ chối. Dispatcher gửi theo Id tăng dần và bỏ qua message của WO đang có message trước chưa gửi được.</details>

### 5.3 Câu hỏi phỏng vấn liên quan

1. **"Interface ERP lỗi giữa đêm thì bạn làm gì?"** — Mở Interface Monitor: lỗi kỹ thuật (broker/ERP không kết nối) hay nghiệp vụ (mã lỗi)? Kỹ thuật: message vẫn an toàn trong Outbox và tự gửi lại khi kết nối lại, chỉ cần theo dõi tuổi message cũ nhất. Nghiệp vụ: đọc payload và mã lỗi, phối hợp key user sửa dữ liệu (mở kỳ, tạo mã vật tư), rồi Resend/Reprocess. Cuối cùng chạy reconciliation để xác nhận hai hệ khớp, ghi vào nhật ký sự cố.
2. **"Làm sao không gửi trùng confirmation?"** — Không thể tránh gửi trùng ở tầng mạng; tránh **ghi sổ trùng**: `MessageId` cố định khi gửi lại, ERP khử trùng; MES có unique `(MessageType, WoNo)` nên một WO chỉ sinh một confirmation dù bấm Complete hai lần.
3. **"MES và ERP lệch tồn kho, bạn tìm nguyên nhân thế nào?"** — Reconciliation theo WO: WO nào Completed mà confirmation chưa ACK; so GI gửi lên với `SerialComponent`; xem message `Rejected`/`Failed`, `Resolve` thủ công; kiểm tra lệnh ERP sửa số lượng sau khi MES đã nhận (ngoài phạm vi, cần quy trình).
4. **"ERP hủy lệnh khi line đang chạy?"** — MES từ chối (WO đã có sản lượng không hủy được, rule R7 M2), trả ACK `Rejected CANNOT_CANCEL`; quy trình đúng là Supervisor dừng/complete sớm WO có lý do, rồi ERP xử lý phần còn lại (TECO trong SAP).
5. **"Interface table với message queue khác nhau thế nào?"** — Cùng bản chất: bảng có cột cờ là một hàng đợi. Interface table đơn giản, dễ debug bằng SQL, nhưng gắn chặt hai DB và phải tự làm polling, khóa, dọn dữ liệu. Queue tách rời hai hệ, có sẵn ack/DLQ, nhưng thêm một thành phần phải vận hành. Outbox/Inbox của MES dùng được với cả hai.

### 5.4 Tài liệu đọc thêm

- microservices.io: "Pattern: Transactional outbox", "Pattern: Idempotent Consumer".
- RabbitMQ docs: "Consumer Acknowledgements and Publisher Confirms", "Dead Letter Exchanges", "Reliability Guide"; .NET client guide cho bản 7.x (API async).
- learn.microsoft.com: "Implement background tasks in microservices with IHostedService"; EF Core "Transactions".
- SAP Help: "Confirmations (PP)", "Goods Movements for Production Orders", movement type 101/261; IDoc `LOIPRO`. Không cần SAP thật, chỉ để biết thuật ngữ khi key user nói chuyện.
- ISA-95 Part 3 / B2MML: định dạng XML chuẩn cho trao đổi Level 3–4 (production schedule, production performance), để biết có chuẩn tồn tại.
- Trong dự án: M2 (state machine, rule R7, `ExternalRef`), M3 (`ScanExecutor`, `TryAutoComplete`), M4b (SQLite outbox của gateway: cùng ý tưởng store-and-forward ở tầng thấp hơn), M6 (`SerialComponent`, notification trong transaction), M3b mục 2.1 (filtered unique index).
