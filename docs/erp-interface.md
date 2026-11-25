# Interface MES ↔ ERP (M8) — đặc tả message v1

> Tài liệu interface giữa ERP (giả lập bằng `MockErp`) và MiniMES. Ngoài đời, đây là văn bản hai đội (ERP và MES) cùng ký trước khi code: ai gửi gì, trường nào bắt buộc, lỗi trả về ra sao.
> Bản trong code: [`src/MiniMes.Contracts/Erp/ErpMessages.cs`](../src/MiniMes.Contracts/Erp/ErpMessages.cs). Hai bản phải khớp nhau; đổi một bên thì sửa bên kia trong cùng commit.
> Thiết kế và lý do: [spec M8](../spec/module-08-erp-integration.md) mục 1.4 (quy tắc I1–I14), 2.1–2.4.

## 1. Quy ước chung

| Mục | Quy ước |
| --- | --- |
| Kênh | RabbitMQ (AMQP 0-9-1), message `persistent`, queue `durable` |
| Định dạng | JSON UTF-8, tên trường **camelCase**, đọc không phân biệt hoa thường |
| Thời gian | UTC, ISO 8601, đến mili giây, hậu tố `Z`: `2026-11-25T00:31:12.345Z`. Bên nhận chấp nhận cả giá trị có offset (`+07:00`) và quy về UTC |
| Số lượng | Số thập phân JSON (`200`, `12.5`), không gửi dạng chuỗi |
| ID message | `messageId` (GUID) do **bên gửi** sinh. Gửi lại cùng một message thì **giữ nguyên** ID (I1). Bên nhận dùng ID để khử trùng (I2) |
| AMQP properties | `message_id` = `messageId`, `type` = `messageType`, `content_type` = `application/json`, `delivery_mode` = 2 |
| Phiên bản | `schemaVersion` = 1. Thêm trường tùy chọn: không tăng version. Đổi/xóa trường: tăng version, bên nhận hỗ trợ cả hai trong thời gian chuyển đổi |

## 2. Envelope

Mọi message có cùng phần vỏ:

| Trường | Kiểu | Bắt buộc | Ý nghĩa |
| --- | --- | :-: | --- |
| `messageId` | GUID | ✔ | ID message, không đổi khi gửi lại |
| `messageType` | string | ✔ | Một trong 5 loại ở mục 3 |
| `schemaVersion` | int | ✔ | `1` |
| `occurredAtUtc` | datetime | ✔ | Thời điểm sự kiện xảy ra ở bên gửi (không phải lúc gửi lại) |
| `source` | string | ✔ | `MockErp` hoặc `MiniMes` |
| `payload` | object | ✔ | Nội dung theo `messageType` |

## 3. Các loại message

### 3.1 `ProductionOrderReleased` (ERP → MES)

MES kiểm tra **hết** các điều kiện dưới đây và báo **mọi** lỗi trong một lần (`code` của `ErpAck` là lỗi đầu tiên, `text` liệt kê tất cả dạng `CODE: diễn giải; CODE: …`), để key user sửa lệnh một lượt.

ERP release lệnh sản xuất. MES kiểm tra toàn bộ (I4), đúng hết thì tạo WO **Draft** với `ExternalRef = erpOrderNo` (I5); sai thì không tạo gì và trả `ErpAck Rejected`.

| Trường | Kiểu | Bắt buộc | Kiểm tra phía MES | Mã lỗi |
| --- | --- | :-: | --- | --- |
| `erpOrderNo` | string ≤ 50 | ✔ | Có, ≤ 50 ký tự / chưa có WO hiệu lực (khác `Cancelled`) cùng số lệnh (I3) | `INVALID_ORDER_NO` / `ORDER_ALREADY_EXISTS` |
| `itemCode` | string | ✔ | Có trong master data MES / đang active / không phải NVL (Raw) / có BOM và routing approved đang hiệu lực | `ITEM_NOT_FOUND` / `ITEM_INACTIVE` / `ITEM_NOT_PRODUCIBLE` / `NO_APPROVED_BOM` / `NO_APPROVED_ROUTING` |
| `qty` | decimal | ✔ | Số nguyên > 0 (WO đếm theo serial) | `INVALID_QTY` |
| `uom` | string | ✔ | Trùng `Item.Uom` của MES, không quy đổi | `UOM_MISMATCH` |
| `lineCode` | string | ✔ | `Line.Code` có trong MES | `LINE_NOT_FOUND` |
| `plannedStartUtc` | datetime | ✔ | | |
| `plannedEndUtc` | datetime | ✔ | Sau `plannedStartUtc` | `INVALID_DATES` |
| `priority` | int | ✔ | 1–9 (1 gấp nhất); ngoài khoảng → dùng 5 | — |

```json
{
  "messageId": "7d1e5c1a-0000-4000-8000-000000000123",
  "messageType": "ProductionOrderReleased",
  "schemaVersion": 1,
  "occurredAtUtc": "2026-11-25T00:30:00.000Z",
  "source": "MockErp",
  "payload": {
    "erpOrderNo": "1000123",
    "itemCode": "PCB-A",
    "qty": 200,
    "uom": "PCS",
    "lineCode": "L1",
    "plannedStartUtc": "2026-11-25T01:00:00.000Z",
    "plannedEndUtc": "2026-11-25T09:00:00.000Z",
    "priority": 3
  }
}
```

### 3.2 `ProductionOrderCancelled` (ERP → MES)

| Trường | Kiểu | Bắt buộc | Kiểm tra phía MES | Mã lỗi |
| --- | --- | :-: | --- | --- |
| `erpOrderNo` | string | ✔ | Có WO hiệu lực với số lệnh này | `ORDER_NOT_FOUND` |
| `reason` | string ≤ 500 | ✔ | WO còn hủy được: chưa có sản lượng (rule R7 của M2) (I7) | `CANNOT_CANCEL` |

```json
{ "messageId": "2b0f…", "messageType": "ProductionOrderCancelled", "schemaVersion": 1,
  "occurredAtUtc": "2026-11-25T02:10:00.000Z", "source": "MockErp",
  "payload": { "erpOrderNo": "1000123", "reason": "Customer order withdrawn" } }
```

### 3.3 `GoodsIssue` (MES → ERP)

Vật tư đã tiêu hao **thực tế** cho WO, gom theo (item, lot) từ `SerialComponent` (I9). Gửi một lần khi WO Completed, **trước** confirmation của cùng WO (I10, I11). Chỉ gửi cho WO có `ExternalRef`.

| Trường | Kiểu | Bắt buộc | Ý nghĩa |
| --- | --- | :-: | --- |
| `erpOrderNo` | string | ✔ | Số lệnh ERP |
| `woNo` | string | ✔ | Số WO của MES, để đối chiếu |
| `lines[]` | array | ✔ | Có thể rỗng (WO không tiêu hao vật tư quản lý theo lot) |
| `lines[].itemCode` | string | ✔ | Mã NVL |
| `lines[].lotNo` | string | ✔ | Số lot MES |
| `lines[].qty` | decimal | ✔ | Tổng lượng đã dùng, > 0 |
| `lines[].uom` | string | ✔ | `Item.Uom` của NVL |

```json
{ "messageId": "c4a9…", "messageType": "GoodsIssue", "schemaVersion": 1,
  "occurredAtUtc": "2026-11-25T08:40:00.000Z", "source": "MiniMes",
  "payload": { "erpOrderNo": "1000123", "woNo": "WO-2611-00061",
    "lines": [ { "itemCode": "RES-10K", "lotNo": "L261103000001", "qty": 400, "uom": "PCS" },
               { "itemCode": "SOLDER-PASTE", "lotNo": "L261103000007", "qty": 12.5, "uom": "G" } ] } }
```

### 3.4 `ProductionConfirmation` (MES → ERP)

| Trường | Kiểu | Bắt buộc | Ý nghĩa |
| --- | --- | :-: | --- |
| `erpOrderNo` | string | ✔ | Số lệnh ERP |
| `woNo` | string | ✔ | Số WO của MES |
| `yieldQty` | int | ✔ | Số đạt ở bước cuối (`QtyGoodLastStep`) |
| `scrapQty` | int | ✔ | Số serial `Scrapped` của WO |
| `final` | bool | ✔ | `true`: lệnh kết thúc. v1 luôn `true` (một confirmation mỗi WO) |
| `confirmedAtUtc` | datetime | ✔ | Lúc WO Completed |

ERP (MockErp) khi chấp nhận: nhập kho thành phẩm `yieldQty` (như SAP auto goods receipt, movement type 101).

```json
{ "messageId": "e81d…", "messageType": "ProductionConfirmation", "schemaVersion": 1,
  "occurredAtUtc": "2026-11-25T08:40:00.000Z", "source": "MiniMes",
  "payload": { "erpOrderNo": "1000123", "woNo": "WO-2611-00061", "yieldQty": 197, "scrapQty": 3,
               "final": true, "confirmedAtUtc": "2026-11-25T08:40:00.000Z" } }
```

### 3.5 `ErpAck` (hai chiều)

Bên nhận báo kết quả **xử lý nghiệp vụ** (I12): ERP trả cho `GoodsIssue`/`ProductionConfirmation`; MES trả cho lệnh bị từ chối (`ProductionOrderReleased`/`Cancelled`). MES không gửi ACK `Accepted` cho lệnh ERP: WO Draft xuất hiện là đủ.

| Trường | Kiểu | Bắt buộc | Ý nghĩa |
| --- | --- | :-: | --- |
| `originalMessageId` | GUID | ✔ | `messageId` của message được trả lời |
| `result` | string | ✔ | `Accepted` hoặc `Rejected` |
| `code` | string | khi `Rejected` | Mã lỗi mục 4 |
| `text` | string | — | Diễn giải cho người đọc |

```json
{ "messageId": "91ce…", "messageType": "ErpAck", "schemaVersion": 1,
  "occurredAtUtc": "2026-12-01T00:20:05.000Z", "source": "MockErp",
  "payload": { "originalMessageId": "e81d…", "result": "Rejected", "code": "PERIOD_CLOSED",
               "text": "Posting period 2026/11 is closed." } }
```

ERP chỉ ghi `messageId` vào danh sách "đã xử lý" khi **chấp nhận**. Message bị từ chối được gửi lại (Resend) **cùng** `messageId` sau khi sửa nguyên nhân, và được xử lý lại. Nhận lại message đã chấp nhận: không ghi sổ lần nữa, gửi lại ACK `Accepted` (ACK cũ có thể đã mất).

## 4. Mã lỗi

| Mã | Bên trả | Khi nào | Ai sửa |
| --- | --- | --- | --- |
| `INVALID_ORDER_NO` | MES | `erpOrderNo` trống hoặc dài hơn 50 ký tự | Đội ERP sửa interface |
| `ITEM_NOT_FOUND` | MES | `itemCode` không có trong master data MES | Kỹ sư công nghệ tạo/import item (M1), rồi IT MES Reprocess |
| `ITEM_INACTIVE` | MES | Item có nhưng `IsActive = false` | Như trên |
| `ITEM_NOT_PRODUCIBLE` | MES | Item là NVL (Raw): mua về, không sản xuất | Key user ERP sửa lệnh (sai mã hàng) |
| `NO_APPROVED_BOM` | MES | Item chưa có BOM approved đang hiệu lực | Kỹ sư công nghệ duyệt BOM |
| `NO_APPROVED_ROUTING` | MES | Item chưa có routing approved đang hiệu lực | Kỹ sư công nghệ duyệt routing |
| `UOM_MISMATCH` | MES | `uom` khác `Item.Uom` | Thống nhất master data hai bên |
| `LINE_NOT_FOUND` | MES | `lineCode` không có | Key user ERP sửa lệnh |
| `INVALID_QTY` | MES | `qty` ≤ 0 hoặc không phải số nguyên | Key user ERP sửa lệnh |
| `INVALID_DATES` | MES | `plannedEndUtc` ≤ `plannedStartUtc` | Key user ERP sửa lệnh |
| `ORDER_ALREADY_EXISTS` | MES | Đã có WO hiệu lực cho `erpOrderNo` (message khác ID) | Kiểm tra phía ERP vì sao gửi trùng; thường chỉ cần Resolve |
| `ORDER_NOT_FOUND` | MES | Hủy lệnh mà MES không có WO hiệu lực | Kiểm tra lệnh đã từng tới MES chưa |
| `CANNOT_CANCEL` | MES | WO đã có sản lượng | Supervisor complete sớm WO có lý do; ERP đóng lệnh phần còn lại |
| `PERIOD_CLOSED` | ERP | Kỳ kế toán đã khóa | Key user ERP mở kỳ tạm, IT MES Resend |

Message không đọc được (JSON hỏng, thiếu `messageId`/`messageType`, `messageType` lạ, `schemaVersion` không hỗ trợ) không có mã lỗi: bên nhận `nack` không requeue, message vào DLQ.

## 5. Topology RabbitMQ

Cả MES và MockErp khai báo **toàn bộ** exchange/queue/binding lúc khởi động (khai báo lặp lại là idempotent), với cùng tham số (`ErpTopology` trong Contracts; khác tham số thì RabbitMQ báo `PRECONDITION_FAILED`). Lý do: exchange không có queue nào bind sẽ bỏ message, nên bên gửi chạy trước bên nhận lần đầu vẫn không mất gì.

| Exchange (direct) | Routing key | Queue | Bên đọc | Nội dung |
| --- | --- | --- | --- | --- |
| `erp.out` | `order` | `mes.erp-in` | MES | `ProductionOrderReleased`, `ProductionOrderCancelled` |
| `erp.out` | `ack` | `mes.erp-ack` | MES | `ErpAck` cho message của MES |
| `mes.out` | `erp` | `erp.mes-in` | MockErp | `GoodsIssue`, `ProductionConfirmation`, `ErpAck` cho lệnh bị từ chối |
| `dlx` | `mes.erp-in` | `mes.erp-in.dlq` | người (management UI) | Message `mes.erp-in` không đọc được |

`mes.erp-in` khai báo `x-dead-letter-exchange = dlx`, `x-dead-letter-routing-key = mes.erp-in`.

**Chạy broker:** `docker compose --profile erp up -d` → management UI `http://localhost:15672` (user/mật khẩu: `RABBITMQ_USER`/`RABBITMQ_PASSWORD` trong `.env`, mặc định dev `minimes` / `ChangeMe-Rabbit1`).
