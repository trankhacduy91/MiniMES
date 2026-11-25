# MiniMES Field Guide: từ ticket ở xưởng đến câu chuyện phỏng vấn

> **Dành cho:** bạn (dev web C#/.NET chuyển sang IT MES), nhắm các nhà máy điện tử/SMT FDI Hàn, Nhật, Đài ở khu công nghiệp.
> **Cách dùng:** tài liệu này **bổ sung** cho [`docs/interview/`](../README.md) (8 tuần) và [`docs/incidents.md`](../../incidents.md). Hai chỗ đó dạy "hệ thống làm gì" và "lỗi lúc code". File này dạy "xưởng gọi bạn lúc 2 giờ sáng thì làm gì" và "kể lại thế nào".

**Hai nhãn dùng xuyên suốt**

| Nhãn | Nghĩa |
| --- | --- |
| **[Tái hiện được]** | Chạy được trên máy bạn bằng simulator, SQL, lệnh trong repo. Có mục "Cách tái hiện" và "Hoàn tác". |
| **[Kinh nghiệm ngành]** | Hay gặp ngoài đời nhưng MiniMES chưa mô phỏng. Đọc để hiểu, kể được ở mức "tôi biết nó tồn tại và sẽ xử lý theo hướng này", không nhận là mình đã làm. |

**Quy tắc trung thực khi phỏng vấn:** MiniMES là mô phỏng. Con số của bạn (p95 24,8 ms, Offline sau 4,1–4,6 s, 2.258.632.705 so với 100.000) là số đo **trong môi trường mô phỏng**; nói rõ như vậy. Cái bạn bán không phải "tôi đã vận hành nhà máy" mà là "tôi hiểu vì sao hệ thống phải thiết kế như thế và tôi điều tra có phương pháp".

## Mục lục

1. Phần 1: Mapping nghiệp vụ (MiniMES ↔ chuẩn ngoài đời; MES khác web CRUD ở đâu)
2. Phần 2: Phương pháp troubleshooting và 7 tình huống sự cố
3. Phần 3: Kịch bản phỏng vấn (pitch, 7 câu chuyện STAR, câu hỏi bẫy)
4. Phụ lục A: Điểm chưa tối ưu của spec (để brainstorm)
5. Phụ lục B: Hộp công cụ (SQL, lệnh, topic)

---

# Phần 1: Mapping nghiệp vụ

## 1.1 MES khác web CRUD ở đâu (mục tiêu 1)

Một web CRUD sai thì người dùng thấy lỗi và F5. Một MES sai thì **hàng vật lý đã được làm ra**: 1.000 board gắn nhầm tụ, hoặc một pallet đã lên xe. Hệ quả là mười điểm khác nhau về thiết kế:

| # | Web CRUD thông thường | MES ở xưởng | Bằng chứng trong MiniMES |
| --- | --- | --- | --- |
| 1 | Lỗi = hiện thông báo, thử lại | Lỗi = **hàng thật đã sản xuất**; cần chặn trước khi xảy ra (interlock / poka-yoke) | Route check 19 case, chặn ở server (M3) |
| 2 | Dữ liệu do người dùng nhập | Dữ liệu chủ yếu do **máy** sinh, người chỉ bổ sung | Gateway OPC UA/Modbus/MQTT (M4, M4b) |
| 3 | Mất kết nối = hiện "thử lại sau" | Mất kết nối = **máy vẫn chạy**, dữ liệu phải đệm và bù | Outbox SQLite, xóa sau PUBACK (ADR-009) |
| 4 | Một request tới hai lần thì idempotent là "nên có" | Máy quét bấm đúp, QoS 1 gửi hai lần là **chuyện hằng ngày** | Duplicate trong 5 s, `msgId` khử trùng, `RowVersion` |
| 5 | Xóa/sửa bản ghi là bình thường | Bản ghi sản xuất là **bằng chứng**; chỉ thêm, không sửa | `AuditLog` có trigger chặn UPDATE/DELETE, `ScanLogs`/`MachineEvents` insert-only |
| 6 | Trạng thái trong DB là sự thật | Sự thật là **tấm vật lý**; DB là bản sao có thể lệch | `RemainingQty` của reel là số "lý thuyết", cần kiểm kê (R10) |
| 7 | Có maintenance window ban đêm | Xưởng chạy 2–3 ca, **không có đêm yên** | Job "bắt kịp" OEE, migrate không downtime là câu hỏi mở |
| 8 | Giờ = giờ server | Có **3 đồng hồ**: server, gateway, PLC; ca đêm qua nửa đêm; ngày sản xuất ≠ ngày lịch | `ts` UTC, ngày sản xuất = ngày bắt đầu ca, luật "gửi muộn ≠ lệch giờ" |
| 9 | Người dùng đọc màn hình | Operator **nghe tiếng bíp, nhìn màu nền**, không đọc chữ | Kiosk nền xanh/đỏ toàn màn hình, âm báo riêng |
| 10 | Số liệu sai thì báo cáo sai | Số liệu sai **im lặng** (đếm sai 65.536 lần) rồi OEE, tồn kho, truy xuất sai theo | Cờ `PerformanceOver100`, `CounterMismatch`; không kẹp số về 100 % |

**Câu nói tóm gọn:** "Ở web, tôi bảo vệ hệ thống khỏi người dùng. Ở MES, tôi còn phải bảo vệ **sản phẩm** khỏi cả hệ thống lẫn người dùng, và bảo vệ **dữ liệu** khỏi chính các thiết bị."

## 1.2 Các tầng ISA-95 (Purdue) và MiniMES

ISA-95 (IEC 62264) chia hệ thống nhà máy thành các level. MES nằm ở **Level 3**.

| Level | Vai trò | Ngoài đời | Trong MiniMES | Ai chịu trách nhiệm ngoài đời |
| --- | --- | --- | --- | --- |
| 4 | Kế hoạch kinh doanh | ERP (SAP, Oracle): đơn hàng, MRP, tồn kho tài chính | **Không làm** (M8 tùy chọn); WO tạo tay hoặc import Excel | IT ERP, Planner |
| 3 | Điều hành sản xuất | **MES**: WO, truy xuất, OEE, chất lượng | `MiniMes.Api` + SQL Server | **IT MES (bạn)** |
| 2 | Giám sát, điều khiển | SCADA/HMI, broker, edge gateway | Mosquitto, `MiniMes.EdgeGateway` | IT MES + Automation |
| 1 | Điều khiển | PLC, bộ điều khiển máy | Simulator: OPC UA server, Modbus slave | Automation, Bảo trì |
| 0 | Quy trình vật lý | Cảm biến, cơ cấu chấp hành | Giá trị `peakTemp`, bộ đếm trong simulator | Bảo trì |

Ý nghĩa thực tế: **sự cố tìm theo chiều dọc.** Triệu chứng ở L3 ("dashboard xám") thường có nguyên nhân ở L2 hoặc L1. Biết ranh giới L2/L3 là biết gọi ai.

## 1.3 Hoạt động điều hành sản xuất (ISA-95 Part 3) ↔ module

ISA-95 Part 3 mô tả các hoạt động mà một MES làm. Phần "MiniMES làm đến đâu" nói thật, không tô hồng.

| Hoạt động ISA-95 Part 3 | Ngoài đời | Module MiniMES | Mức |
| --- | --- | --- | --- |
| **Production dispatching** (phát lệnh) | Planner chọn WO nào chạy line nào, theo thứ tự nào | M2: `Priority`, dispatch list theo line, kiosk chỉ hiện WO Released/InProgress | Có |
| Detailed scheduling (lập lịch chi tiết) | APS, Gantt, tính năng lực hữu hạn | **Không làm** (B10 bỏ Gantt) | Không |
| **Resource management** (vật tư, thiết bị, nhân sự) | Biết reel nào ở máy nào, máy nào sẵn sàng | M1 master data, M6 lot, nạp vật tư, trạng thái máy | Có |
| **Execution management** (thực thi) | Chặn sai trình tự, hướng dẫn công việc | M3 route check, FAI gate, SOP tại kiosk | Có |
| **Tracking** (theo dõi, truy xuất) | Genealogy: board nào dùng lot nào, đang ở đâu | M6, M3b: truy xuất ngược/xuôi tới thùng/pallet | Có |
| **Data collection** (thu thập) | Lấy dữ liệu máy và người | M4, M4b: MQTT/OPC UA/Modbus, scan | Có |
| **Performance analysis** (phân tích hiệu suất) | OEE, Pareto, FPY | M5, báo cáo FPY/RTY | Có |
| **Quality operations** | IQC, IPQC, SPC, NCR, Hold | M6 IQC, M7 | Có |
| Maintenance operations | PM/BM, MTBF/MTTR | M10 chưa làm | Không |

**Đối tượng dữ liệu ISA-95 Part 2:** Material (Item, Lot, Serial), Equipment (Machine, Station, Line, Area, Site), Personnel (user + role), Process segment (`RoutingStep`). Topic UNS `minimes/{site}/{area}/{line}/{machine}/{kind}` dùng đúng thứ bậc này.

## 1.4 Chuẩn và thực hành ngoài đời ↔ tính năng

Cột "Mức bám" nói thật: **Khái niệm** (làm theo tinh thần, chưa chứng nhận), **Một phần**, **Không** (biết tồn tại).

| Chủ đề | Chuẩn / thực hành | Tính năng MiniMES | Mức bám |
| --- | --- | --- | --- |
| Kiến trúc | ISA-95 / IEC 62264, Purdue model | Tầng L3/L2/L1, UNS | Khái niệm |
| OEE | ISO 22400-2 (KPI), SEMI E10 (trạng thái thiết bị), TPM "Six Big Losses" | `OeeCalculator`: A × P × Q, micro-stop < 60 s, Pareto lý do dừng | Khái niệm (công thức chuẩn, quy ước chi tiết do dự án chọn) |
| Trạng thái máy | Productive, Standby, Down, Planned... (SEMI E10) | `Running / Idle / Down / Setup / PlannedStop / Offline` | Khái niệm |
| Truy xuất | ISO 9001 §8.5.2, IATF 16949 §8.5.2.1 (nhận dạng, truy xuất), IPC-1782 (truy xuất điện tử) | Genealogy lot ↔ serial ↔ thùng ↔ pallet bằng recursive CTE | Khái niệm |
| Kiểm tra vật tư đầu vào | AQL (ISO 2859-1 / ANSI Z1.4) | IQC: `PendingIqc` → `Available`/`IqcRejected`, chặn nạp reel | Một phần (không có bảng tra AQL) |
| Linh kiện nhạy ẩm | IPC/JEDEC J-STD-020, J-STD-033 (MSL, floor life) | Chỉ nhắc (P2), chưa code | Không |
| First Article | FAI (SMT: sau setup/đổi model/đổi ca) | WO `RequireFai`, chặn serial thứ 2 (`FaiNotApproved`), phiếu FAI | Khái niệm |
| SPC | AIAG SPC, Western Electric rules, Cp/Cpk (khách ô tô thường đòi ≥ 1,33) | I-MR, 3 rule (WE1, WE2, WE4), Cpk, SPC tự động từ `peakTemp` | Một phần |
| Hàng không phù hợp | NCR, MRB, disposition (Use as is / Rework / Scrap / RTV), SCAR/8D | NCR 4 trạng thái, tách người đề xuất và người duyệt | Khái niệm (không có CAPA) |
| Phòng ngừa lỗi | Poka-yoke, Jidoka (Toyota) | Route check, chặn nạp reel sai, chặn Hold | Khái niệm |
| Gọi hỗ trợ | Andon (TPS) có leo thang | Raise/Ack/Resolve, leo thang 3 và 10 phút, tự raise khi Down ≥ 60 s | Khái niệm |
| Bằng chứng không sửa được | Data integrity (ALCOA+), audit khách IATF | `AuditLog` + trigger, `HoldRecords`, `ScanLogs` insert-only | Khái niệm |
| Giao thức máy | OPC UA (IEC 62541), Modbus TCP, MQTT (ISO/IEC 20922) | Gateway: subscription, polling, MQTT QoS 1/LWT/retained | Có (cả ba chạy với simulator) |
| Giao tiếp máy SMT | IPC-CFX (IPC-2591), IPC-HERMES-9852, SECS/GEM (bán dẫn), S7/MC/FINS (PLC hãng) | Không code; chỉ nêu ở M4b | Không |
| Dữ liệu IIoT | Unified Namespace, Sparkplug B | UNS theo ISA-95; Sparkplug bị loại (ADR-008) | Một phần |
| Đóng gói / giao hàng | Nhãn khách hàng, GS1 SSCC | Serial → thùng → pallet, ZPL | Một phần |

## 1.5 Ai gọi bạn, và gọi ai khi cần

| Vai trò ngoài đời | Họ nói gì khi có sự cố | Việc của họ | Bạn cần từ họ |
| --- | --- | --- | --- |
| Operator | "Scan không được", "máy đỏ" | Làm theo màu và tiếng bíp | **Đọc nguyên văn** câu trên màn hình, hoặc chụp ảnh |
| Trưởng ca / Supervisor | "Line đứng 20 phút rồi" | Giữ sản lượng, quyết định tạm dừng | Mức ảnh hưởng, quyết định có chạy tiếp không |
| QC / QA | "Chart đỏ", "Hold lô này" | Quyết định chất lượng | Quyết định Hold/Release (bạn **không** quyết) |
| Bảo trì / Automation | "Máy vẫn chạy mà MES báo xám" | Biết PLC, thanh ghi, IP | Tài liệu thanh ghi, xác nhận máy chạy thật |
| IT hạ tầng | "Switch đã reset" | Mạng, VLAN, firewall, server | Log mạng, thời điểm thay đổi |
| Kho | "Reel này không có trong hệ thống" | Nhận hàng, in nhãn | Số lượng thực tế, nhãn gốc |
| Planner / IT ERP | "WO chưa về MES" | Kế hoạch, đồng bộ ERP | Dữ liệu nguồn |

---

# Phần 2: Phương pháp troubleshooting và 7 tình huống sự cố

## 2.1 Sáu bước điều tra (dùng cho mọi ticket)

| Bước | Hỏi gì | Công cụ trong MiniMES |
| --- | --- | --- |
| 1. **Triệu chứng** | Chính xác ai thấy gì, lúc nào? Nguyên văn câu trên màn hình? | Ảnh chụp, reason code |
| 2. **Phạm vi** | Một trạm, một line, hay cả nhà máy? Một board hay mọi board? Bắt đầu từ lúc nào, có gì **vừa thay đổi** (đổi PLC, patch, đổi switch, đổi master data)? | So sánh nhiều trạm; `AuditLog` cho thay đổi master data |
| 3. **Đi theo chặng** | Dữ liệu đi qua những chặng nào? Chặng nào còn sống? | PLC → gateway → outbox → broker → ingest → DB → SignalR → màn hình |
| 4. **Giả thuyết có bằng chứng** | Mỗi giả thuyết cần một phép đo loại trừ được nó | SQL, log, MQTT Explorer, `Test-NetConnection` |
| 5. **Xử lý** | Cứu line trước (workaround), sửa gốc sau (fix). Cho phép của ai? | Quy trình, không sửa DB "cho qua" |
| 6. **Ghi lại** | Ghi nguyên nhân, mốc thời gian, bài học | `docs/incidents.md` |

**Bốn tầng nguyên nhân (phục vụ mục tiêu 2 và 3):**

| Tầng | Ví dụ | Dấu hiệu | Người phối hợp |
| --- | --- | --- | --- |
| **Data** | Master data sai, số làm tròn, mapping thanh ghi sai | Hệ thống chạy "đúng" nhưng số sai; không có lỗi nào | QC, Planner, Automation |
| **Logic** | Rule chặn đúng nhưng quy trình thiếu, race condition | Lỗi lặp lại theo kịch bản; kiosk báo BLOCKED chứ không phải 500 | Supervisor, QC |
| **Network** | Switch, firewall, broker, DNS, đồng hồ | Nhiều máy cùng "xám" một lúc; timeout đúng bằng cấu hình | IT hạ tầng |
| **Hardware I/O** | PLC, cảm biến, đầu quét, máy in nhãn | Chỉ một thiết bị; lỗi theo vật lý (đổi cáp là hết) | Bảo trì, Automation |

**Ba nguyên tắc không phá:**

1. **Không `UPDATE` dữ liệu sản xuất để "cho qua".** Mất `StatusBeforeHold`, mất audit, hồ sơ NCR không khớp. Cần can thiệp thì có người duyệt và để vết.
2. **Hỏi "chặn đúng hay chặn sai?" trước khi hỏi "sửa thế nào?".** Ở 90 % ticket scan, hệ thống chặn đúng.
3. **Quyết định chất lượng không phải của IT.** Bạn cung cấp dữ liệu, phạm vi và rủi ro; QC quyết định Hold/Release.

## 2.2 Thang mức độ ảnh hưởng

| Mức | Nghĩa | Ví dụ | Thời gian phản hồi mong đợi |
| --- | --- | --- | --- |
| **S1** | Line dừng, hoặc có thể ra hàng không truy xuất được | Mọi kiosk OFFLINE | Ngay |
| **S2** | Line vẫn chạy nhưng dữ liệu hoặc chất lượng đang bị rủi ro | Bộ đếm sai, SPC drift | Trong ca |
| **S3** | Chỉ ảnh hưởng báo cáo, chưa chạm line | OEE lệch vài % | Trong ngày |

## 2.3 Mẫu ghi ticket (dùng khi tập)

```
Ticket:       <tiêu đề, một dòng>
Mức:          S1 / S2 / S3        Phạm vi: <trạm / line / toàn xưởng>
Báo bởi:      <ai>, lúc <giờ nhà máy>
Triệu chứng:  "<nguyên văn>"
Thay đổi gần: <đổi gì trước đó>
Bằng chứng:   <log / SQL / ảnh>
Nguyên nhân:  <tầng + mô tả>
Xử lý tạm:    <việc, người duyệt, giờ>
Xử lý gốc:    <việc, chủ sở hữu, hạn>
Dữ liệu cần sửa/đối chiếu: <có / không>
```

---

## INC-01: Máy lò reflow chuyển xám, bảo trì nói máy vẫn chạy **[Tái hiện được]**

| | |
| --- | --- |
| **Mức** | **S2**: line vẫn chạy, nhưng dashboard, bộ đếm và SPC của lò mất dữ liệu |
| **Tầng** | Network (hoặc Hardware I/O của PLC) |
| **Tham chiếu** | `docs/interview/week-04.md` Drill B, ADR-009 |

**Triệu chứng nguyên văn.** Quản đốc: "Lò reflow bên MES xám từ 14:10 rồi. Anh bảo trì đứng cạnh nói lò vẫn chạy bình thường. Cái nào đúng?"

**Điểm mấu chốt.** Cả hai đúng. **Offline = MES không nghe thấy máy; Down = máy báo mình đang dừng.** Hai trạng thái do hai người xử lý và hai cách tính trong OEE. MiniMES cố ý **không** tự raise Andon máy khi Offline, vì máy không hỏng.

**Điều tra theo chặng**

| Chặng | Kiểm tra | Nếu hỏng thì thấy |
| --- | --- | --- |
| Máy ↔ gateway | Log gateway; `Test-NetConnection <ip-lò> -Port 4840` (Modbus là 502, lab dùng 5020) | `DISCONNECTED`, `connect timed out` |
| Gateway sống? | MQTT Explorer, topic `minimes/VN-BN01/_sys/gateway/GW01/status` | `offline` (do LWT phát hộ) |
| Gateway ↔ broker | File `data/outbox.db` (bảng `Outbox`) đang đầy lên không? | Số dòng tăng |
| Broker ↔ API | Log `MqttIngestService`; các máy MQTT khác còn online không? | Nhiều máy cùng xám |

Một máy xám, các máy khác bình thường → nghi **máy ↔ gateway**. Hai máy của cùng gateway xám sau khoảng 30 giây, thẻ gateway đỏ ngay → **gateway chết**. Mọi máy xám → **broker hoặc API**.

```sql
-- Dòng thời gian trạng thái của lò hôm nay (State: 0 Running, 1 Idle, 2 Down, 3 Setup, 4 PlannedStop, 5 Offline)
SELECT CHOOSE(h.State + 1,'Running','Idle','Down','Setup','PlannedStop','Offline') AS State, h.StartAt, h.EndAt,
       DATEDIFF(second, h.StartAt, ISNULL(h.EndAt, SYSUTCDATETIME())) AS Sec
FROM MachineStateHistory h JOIN Machines m ON m.Id = h.MachineId
WHERE m.Code = 'L1-REFLOW-01' AND h.StartAt >= CAST(SYSUTCDATETIME() AS date) ORDER BY h.StartAt;

-- Sự kiện kết nối (Kind = 4): ai báo offline, lúc nào
SELECT TOP 20 e.MachineTs, e.ReceivedAt, e.State FROM MachineEvents e JOIN Machines m ON m.Id = e.MachineId
WHERE m.Code = 'L1-REFLOW-01' AND e.Kind = 4 ORDER BY e.Id DESC;
```

**Nguyên nhân gốc thường gặp ngoài đời**

- Bảo trì **đổi IP** PLC hoặc đổi PLC mà không báo IT.
- Switch của tủ line reset; VLAN/firewall sửa.
- Chứng chỉ OPC UA **không được trust** (production phải `SignAndEncrypt`, trust thủ công, chứng chỉ hết hạn).
- Cổng 4840 đã có chủ (xem `docs/incidents.md`, "OPC UA server tự gọi chính nó").

**Immediate action (cứu line)**

1. Xác nhận với bảo trì: máy chạy thật. Báo trưởng ca: "Line không bị chặn. Scan vẫn hoạt động vì kiosk không đi qua gateway."
2. Tạm thời ghi **số đếm tay** ở đầu và cuối ca để đối chiếu sau.
3. Không restart ingest hay API (không liên quan, còn kéo theo mọi máy khác).

**Long-term fix**

- Thêm vào checklist "đổi PLC/IP/switch": **báo IT MES trước** (change management).
- Cảnh báo cho IT khi máy Offline quá N phút (hiện chỉ hiển thị trên dashboard, xem Phụ lục A mục 3).
- Theo dõi ngày hết hạn chứng chỉ; IP tĩnh hoặc DHCP reservation cho PLC.

**Hậu quả dữ liệu cần nhớ.** Bộ đếm là **tích lũy**, nên khi nối lại, sự kiện đếm đầu tiên mang cả tổng của khoảng mất kết nối: **tổng đúng, nhưng sản lượng theo giờ bị dồn vào một thời điểm**. PLC không đệm giúp bạn; gateway chỉ đệm những gì nó đã đọc được.

**Cách tái hiện:** simulator gõ `opcua stop`, xem ô lò Offline sau 4–5 giây và không có Andon. Rồi tắt gateway (Ctrl+C), thấy thẻ gateway đỏ ngay và máy của nó Offline sau khoảng 30 giây.
**Hoàn tác:** `opcua start` (hoặc chạy lại simulator), chạy lại gateway.

**Checklist tự kiểm:** [ ] giải thích Offline ≠ Down cho người không biết IT · [ ] đi đủ 4 chặng · [ ] nêu 3 nguyên nhân ngoài đời · [ ] nói được vì sao không Andon.

---

## INC-02: Số đếm máy dán keo nhảy lên hàng tỷ, OEE hơn 100 % **[Tái hiện được]**

| | |
| --- | --- |
| **Mức** | **S2**: line chạy, nhưng OEE, báo cáo sản lượng, cảnh báo đều sai; không có lỗi nào bật lên |
| **Tầng** | Data (cấu hình mapping), gốc ở Hardware I/O (thứ tự word của PLC) |
| **Tham chiếu** | `docs/incidents.md` ("Máy dán keo báo 2,26 tỷ"), Drill C tuần 4 |

**Triệu chứng nguyên văn.** Trưởng ca: "Hôm nay OEE máy dán keo 100 000 %. Mà từ hôm bảo trì thay PLC tới giờ, tổng sản lượng cứ nhảy lên hàng chục nghìn một lúc."

**Điều tra**

```sql
-- Mỗi lần máy làm 1 sản phẩm, Delta tăng 65.536? Đó là chữ ký của đảo word
SELECT TOP 20 e.MachineTs, e.Counter, e.Delta, e.IsReset
FROM MachineEvents e JOIN Machines m ON m.Id = e.MachineId
WHERE m.Code = 'L1-GLUE-01' AND e.Kind = 2 ORDER BY e.Id DESC;

-- Snapshot OEE: bit 1 = PerformanceOver100, bit 8 = CounterMismatch
SELECT TOP 10 s.ShiftDate, s.Hour, s.TotalCount, s.ScanCount, s.GoodCount, s.Performance, s.Warnings
FROM OeeSnapshots s JOIN Machines m ON m.Id = s.MachineId
WHERE m.Code = 'L1-GLUE-01' AND (s.Warnings & 1 = 1 OR s.Warnings & 8 = 8) ORDER BY s.Id DESC;
```

Điều chứng minh: `Delta` là **bội của 65.536**; `TotalCount` lệch xa `ScanCount` (cờ `CounterMismatch`); `Performance` vọt (cờ `PerformanceOver100`).

**Nguyên nhân gốc.** Bộ đếm uint32 nằm trên hai thanh ghi 16-bit. PLC mới lưu **word thấp trước** (`CDAB`), cấu hình gateway vẫn ghép `ABCD`. HR0 = `0x86A0`, HR1 = `0x0001`: đúng là `0x0001_86A0 = 100.000`, ghép sai ra `0x86A0_0001 = 2.258.632.705`. Chất lượng vẫn `Good`, không exception.

Những họ lỗi cùng kiểu trên Modbus (đều trả về **một con số hợp lệ**): lệch địa chỉ 1 (40001 là địa chỉ 0), đọc nhầm FC04 thay FC03, có dấu/không dấu, byte order trong word.

**Immediate action**

1. Báo trưởng ca và QC: **số của máy này từ giờ X là sai, đừng dùng cho báo cáo**. Số đếm tay là nguồn tạm.
2. Đọc **thô** hai thanh ghi (Modbus Poll, `mbpoll` hoặc `docs/learning/labs/modbus-lab.cs`), ghép tay theo hai cách; cách nào ra số hợp lý là thứ tự đúng.
3. Sửa `wordOrder` trong `src/MiniMes.EdgeGateway/gateway.tags.json`, restart gateway.

**Long-term fix**

- **Quy trình thay PLC:** commissioning phải đối chiếu một giá trị đã biết (màn hình HMI) với giá trị MES trước khi coi là xong.
- **Kiểm tra hợp lý cho bộ đếm.** Hiện khoảng hợp lý (`plausible range`) chỉ áp cho tag quy trình như `peakTemp`, bộ đếm chưa có; một ràng buộc "tốc độ đếm không vượt tốc độ lý thuyết" sẽ đánh `Bad` ngay (Phụ lục A mục 4).
- **Xử lý dữ liệu đã nhập sai.** `MachineEvents` insert-only: không có thao tác "vô hiệu một khoảng" có audit. Ngoài đời đây là yêu cầu bắt buộc (Phụ lục A mục 5).

**Cách tái hiện:** đổi `wordOrder` của `L1-GLUE-01` từ `CDAB` sang `ABCD`, restart gateway, đọc `Delta`. **Hoàn tác:** đổi lại `CDAB` và restart; xóa dữ liệu sai nếu cần ở DB dev.

**Checklist tự kiểm:** [ ] tự ghép tay 2 thanh ghi ra đúng số · [ ] giải thích 65.536 · [ ] nêu 3 họ lỗi Modbus khác · [ ] biết MiniMES hiện chưa có "vô hiệu dữ liệu" và vì sao cần.

---

## INC-03: Mất mạng giữa line và server 90 giây **[Tái hiện được]**

| | |
| --- | --- |
| **Mức** | **S2**: line chạy, dashboard đứng hình, Andon tự động và dữ liệu theo giờ có thể trễ |
| **Tầng** | Network |
| **Tham chiếu** | Drill A tuần 4, ADR-008/009, `docs/incidents.md` ("Gửi bù đủ message nhưng sản lượng theo giờ vẫn sai") |

**Triệu chứng nguyên văn.** Quản đốc: "Switch tủ line 1 reset hồi 14:30, mất mạng chừng một phút rưỡi. Có mất sản lượng không? Báo cáo giờ 14 có sai không?"

**Điều tra**

```sql
-- Message gửi bù: ReceivedAt muộn nhiều so với MachineTs. MachineTs vẫn phải đúng giờ MÁY
SELECT e.MachineTs, e.ReceivedAt, DATEDIFF(second, e.MachineTs, e.ReceivedAt) AS LagSec, e.Counter, e.Delta
FROM MachineEvents e JOIN Machines m ON m.Id = e.MachineId
WHERE m.Code = 'L1-GLUE-01' AND e.Kind = 2 AND e.ReceivedAt >= DATEADD(minute, -10, SYSUTCDATETIME())
ORDER BY e.MachineTs;

-- Bằng chứng không mất: tổng Delta = hiệu bộ đếm đầu và cuối
SELECT SUM(e.Delta) AS SumDelta, MAX(e.Counter) - MIN(e.Counter) AS CounterSpan
FROM MachineEvents e JOIN Machines m ON m.Id = e.MachineId
WHERE m.Code = 'L1-GLUE-01' AND e.Kind = 2 AND e.MachineTs >= DATEADD(minute, -10, SYSUTCDATETIME());
```

Ở `data/outbox.db` (SQLite, DB Browser for SQLite), bảng `Outbox` đầy lên trong lúc mất mạng rồi về rỗng.

**Vì sao không mất.** (1) Gateway ghi **mọi** message vào outbox trước, chỉ xóa sau khi broker trả PUBACK (QoS 1). (2) Bộ đếm là **tích lũy**, mất một message chỉ mất độ mịn. (3) `msgId` cố định theo nội dung nên gửi trùng không nhân đôi.

**Bẫy đã gặp (nói được khi phỏng vấn).** Gửi bù đủ message nhưng sản lượng theo giờ vẫn sai, vì luật "ts lệch quá 60 giây là đồng hồ PLC sai" kéo message cũ về giờ nhận. Sửa: message từ gateway có `ts` ở quá khứ tới 7 ngày là **gửi muộn**, giữ nguyên `ts`. Bài học: "đến muộn" và "đồng hồ sai" trông giống nhau nếu chỉ nhìn `ts`.

**Immediate action**

1. **Đừng xóa `outbox.db`, đừng "dọn" nó.** Đó là sản lượng chưa gửi.
2. Đừng restart gateway chỉ để "cho chắc"; hàng đợi vẫn còn nhưng thêm rủi ro.
3. Báo trưởng ca: dashboard đứng hình trong lúc mất mạng, scan ở kiosk vẫn chạy nếu kiosk ↔ API không bị cắt (xem INC-07).
4. Kiểm tra Andon trong khoảng mất mạng: máy Down lúc đó chỉ raise Andon **sau** khi nối lại.

**Long-term fix**

- Giám sát độ sâu outbox (cảnh báo khi vượt ngưỡng) và tuổi dòng cũ nhất. Cấu hình hiện tại: tối đa 500.000 dòng hoặc 7 ngày, đầy thì bỏ bản cũ nhất và log Error.
- Switch có UPS và cấu hình dự phòng; NTP cho PLC và gateway.
- Hỏi nhà máy: mất mạng tối đa bao lâu thì chấp nhận? Từ đó tính kích thước outbox.

**Cách tái hiện:** gateway đang chạy, `docker stop mes-mosquitto`, chờ 60–90 giây, `docker start mes-mosquitto`. **Hoàn tác:** broker đã bật lại là đủ.

**Checklist tự kiểm:** [ ] nói được 3 cơ chế chống mất · [ ] chạy 2 câu SQL ở trên và đọc kết quả · [ ] kể bẫy "gửi muộn ≠ lệch giờ" · [ ] biết khi nào outbox tràn và mất gì.

---

## INC-04: "Hệ thống không cho quét", line đứng 25 phút **[Tái hiện được]**

| | |
| --- | --- |
| **Mức** | **S1** về cảm nhận (line đứng), nhưng thường là **S3** về kỹ thuật vì hệ thống chặn đúng |
| **Tầng** | Logic (đúng thiết kế) + Data (master data/quy trình) |
| **Tham chiếu** | Tuần 3 (reason code), tuần 7 (FAI), `docs/learning/M7-step08b-fai.md` |

**Triệu chứng nguyên văn.** Trưởng ca gọi: "WO mới vừa Release. Board đầu quét được, board thứ hai báo đỏ. Cả line đứng chờ. MES lỗi à?"

**Điều tra (không đoán, đọc lý do)**

1. Nhờ operator **đọc nguyên văn** câu đỏ. Ở đây: `FaiNotApproved`.
2. Kiểm tra:

```sql
SELECT w.WoNo, w.Status, w.RequireFai, w.FaiStatus, w.FaiSerialNo FROM WorkOrders w WHERE w.WoNo = '<WO>';
-- Rồi chạy bộ "điều tra một serial" (docs/interview/week-03.md, mục SQL)
```

`FaiStatus = Pending`, `FaiSerialNo` là board đầu: cổng FAI đang chờ **QC duyệt phiếu**. Hệ thống chặn đúng.

**Bảng phân loại nhanh các lý do chặn hay gặp**

| `reasonCode` / `VerifyCode` | Chặn đúng khi... | Ai xử lý | IT làm gì |
| --- | --- | --- | --- |
| `FaiNotApproved` | FAI đang chờ QC | QC | Hối QC, xem hàng đợi FAI |
| `MaterialNotLoaded` | Trạm thiếu reel đúng | Operator/Kho | Chỉ cách nạp reel; kiểm kê nếu số sai |
| `LotNotIqcPassed` | Reel chưa qua IQC | QC | Không có nút cho qua |
| `SerialHold` / `LotOnHold` | Đang Hold | QC | Cung cấp danh sách, không Release hộ |
| `SkippedStep`, `MustGoRepair`, `WrongWo` | Board sai đường | Supervisor | Chỉ board đi đâu |
| `StationNotInRoute` | Routing thiếu bước | **Master data** | Đây mới là lỗi dữ liệu thật |

**Khi nào mới là lỗi hệ thống:** reason code **không khớp** lịch sử scan, hoặc kiosk báo 500/OFFLINE thay vì BLOCKED.

**Nguyên nhân gốc ở tầng quy trình.** Line chạy FAI nhưng QC không được báo, hoặc QC không đủ người ở đầu ca. Tổn thất "chờ QC" không có chủ.

**Immediate action**

1. Gọi QC chấm FAI ngay; nói rõ WO, serial FAI, đang đứng bao lâu.
2. Nói trưởng ca: "Hệ thống chặn đúng, line đang chờ QC chứ không chờ IT."
3. **Tuyệt đối không** sửa `FaiStatus` hoặc tắt `RequireFai` để cho chạy.

**Long-term fix**

- Andon loại Quality tự mở khi FAI chờ quá N phút (leo thang tới trưởng QC).
- Phân loại thời gian chờ này thành lý do dừng riêng (đã có hướng `QC-WAIT` ở M5) để Pareto cho thấy "chờ QC" chiếm bao nhiêu.
- Với vài loại FAI, cho QC duyệt ngay tại line (tablet) thay vì phòng QC.

**Cách tái hiện:** tạo WO 20 pcs **có** `RequireFai`, Release, mở kiosk, quét board thứ hai (`FaiNotApproved`). **Hoàn tác:** duyệt FAI bằng `qc01`.

**Checklist tự kiểm:** [ ] thuộc bảng reason code · [ ] nói được cách trả lời trưởng ca trong 30 giây · [ ] phân biệt "chặn đúng" với "lỗi hệ thống" · [ ] giải thích vì sao không sửa DB.

---

## INC-05: Tồn kho reel trên MES khác kho thực, board bị chặn thiếu vật tư **[Tái hiện được]**

| | |
| --- | --- |
| **Mức** | **S1** nếu reel báo hết khi còn thật; **S2** nếu truy xuất sai lot (rủi ro khi recall) |
| **Tầng** | Data (trạng thái sai so với vật lý) + quy trình thao tác |
| **Tham chiếu** | Tuần 6, `spec/module-06-material-traceability.md`, `docs/incidents.md` ("Kem hàn bị trừ nhiều hơn 57 %") |

**Triệu chứng nguyên văn.**
- Operator: "Reel tụ này còn nguyên, mà quét nạp báo `LotEmpty`."
- Hoặc: "Board đang quét báo thiếu vật tư, dù tôi thấy reel gắn đầy trên feeder."
- Hoặc QC: "Khách báo lỗi tụ. Hệ thống ghi board dùng reel A, nhưng operator nhớ là đã đổi sang reel B từ nửa ca."

**Điểm mấu chốt.** `MaterialLots.RemainingQty` là số **lý thuyết** (mỗi scan OK trừ định mức BOM). Hao hụt thật, reel đổi mà không quét tháo/nạp, linh kiện rơi vãi, đều làm số lệch tấm vật lý (quy tắc R10 trong spec). Đây là bài toán "trạng thái vật lý ≠ trạng thái hệ thống".

**Điều tra**

```sql
-- Reel này đã bị trừ bao nhiêu và ở đâu? So sánh tổng tiêu hao ghi nhận với số còn lại
SELECT l.LotNo, l.Qty AS Received, l.RemainingQty, l.Status,    -- Status: 0 Available, 1 Hold, 2 Consumed, 3 PendingIqc, 4 IqcRejected, 5 Scrapped, 6 Returned
       COALESCE(SUM(sc.Qty), 0) AS Consumed, l.Qty - COALESCE(SUM(sc.Qty), 0) AS ExpectedRemaining
FROM MaterialLots l LEFT JOIN SerialComponents sc ON sc.LotId = l.Id
WHERE l.LotNo = '<lot>' GROUP BY l.LotNo, l.Qty, l.RemainingQty, l.Status;
-- Lưu ý: lot được tách (LotGenealogy) thì phần tách ra không nằm trong SerialComponents.

-- Ai nạp reel nào lên trạm nào, đã tháo chưa (UnloadedAt NULL = đang ở trạm)
SELECT st.Code, l.LotNo, ml.LoadedBy, ml.LoadedAt, ml.UnloadedAt, ml.UnloadedBy, ml.FifoOverrideBy
FROM MaterialLoads ml JOIN Stations st ON st.Id = ml.StationId JOIN MaterialLots l ON l.Id = ml.LotId
WHERE st.Code = 'L1-SMT-01' ORDER BY ml.LoadedAt DESC;

SELECT TOP 20 * FROM MaterialVerificationLogs ORDER BY Id DESC;   -- lý do verify từng lần
```

**Nguyên nhân gốc (ba nhóm)**

1. **Quy trình:** đổi reel nhưng không quét tháo và quét nạp → các board sau bị ghi vào reel cũ (traceability sai, rủi ro lớn nhất).
2. **Số lý thuyết lệch thực tế:** hao hụt (cắt đầu reel, rơi) làm reel "hết" trước hoặc sau khi số báo hết.
3. **Dữ liệu:** định mức/độ chính xác (incident kem hàn: cột `decimal(18,3)` làm tròn 0,0006363 thành 0,001, trừ nhiều hơn 57 %).

**Immediate action**

1. **Không** sửa `RemainingQty` bằng SQL. Dùng thao tác **tháo reel có nhập số thực** (stock correction được audit).
2. Reel nạp nhầm so với ghi nhận: dừng, báo QC, ghi lại **khoảng thời gian nghi ngờ** (từ lúc đổi tới lúc phát hiện).
3. QC quyết định Hold theo khoảng thời gian/trạm; IT cung cấp danh sách board đi qua trạm trong khoảng đó.
4. Báo kho kiểm kê reel, đối chiếu nhãn.

**Long-term fix**

- Đào tạo + kiosk nhắc: không cho nạp reel mới khi reel cũ chưa tháo (hoặc tự tháo).
- Cân hoặc đếm lại reel gần hết (phương án thực tế ở nhà máy); đặt ngưỡng cảnh báo "còn ít".
- Kiểm tra kiểu cột ở **cả hai đầu** khi dữ liệu chảy giữa module (bài học kem hàn).
- Đối chiếu định kỳ: tổng tiêu hao theo BOM so với xuất kho thực.

**Cách tái hiện:** nhận 3 reel `CAP-100NF`, IQC Pass, nạp lên `L1-SMT-01`, chạy vài board, rồi `SELECT` ở trên; thử nạp reel thứ hai khi chưa tháo reel đầu và nạp reel chưa IQC (`LotNotIqcPassed`). **Hoàn tác:** tháo reel đúng quy trình.

**Checklist tự kiểm:** [ ] giải thích `RemainingQty` là số lý thuyết · [ ] trả lời "khách báo lỗi tụ" bằng SQL trong 30 phút · [ ] biết vì sao không sửa tay số tồn.

---

## INC-06: Nhiệt độ lò reflow trôi, SPC báo, hàng vẫn đạt **[Tái hiện được]**

| | |
| --- | --- |
| **Mức** | **S2**: chưa có hàng hỏng, nhưng có thể sắp ra hàng hỏng; quyết định sai hai chiều đều đắt |
| **Tầng** | Hardware I/O (lò/cảm biến) phát hiện qua Data |
| **Tham chiếu** | Tuần 7 (SPC, Hold), `docs/learning/M7-step06-spc-sources.md` |

**Triệu chứng nguyên văn.** QC: "Chart nhiệt độ đỉnh lò đỏ từ 10 phút rồi. Hàng ra vẫn đạt AOI. Đây là báo giả hay thật? Anh có dừng lò không?"

**Điều tra**

- Chart `peakTemp`: rule nào báo? **WE4 (7 điểm cùng phía)** là dịch nhỏ kéo dài; **WE1** là cú sốc.
- Alert `DataGap` nghĩa là **mất dữ liệu**, không phải trôi. Máy Offline mà không phải lò hỏng.

```sql
SELECT TOP 10 * FROM SpcAlerts ORDER BY Id DESC;           -- rule nào, từ lúc nào
SELECT TOP 20 * FROM ProcessValues ORDER BY Id DESC;       -- giá trị gần nhất, cờ chất lượng
```

- `peakTemp` mean 245 °C, σ 0,8; UCL 247,4; USL 255. Lò trôi 0,3 °C/phút thì alert WE4 ở khoảng 247 °C, **còn xa USL 255 °C**: SPC báo trước khi ra hàng hỏng.

**Nguyên nhân gốc ngoài đời.** Điện trở gia nhiệt suy giảm, cảm biến lệch, thay đổi cấu hình profile, đổi lô keo hàn. Bảo trì xác định; IT chỉ phát hiện.

**Immediate action**

1. IT **không dừng lò**. Báo QC và Supervisor ngay: chart, rule, thời điểm bắt đầu, nhiệt độ hiện tại so USL.
2. QC quyết định: tiếp tục theo dõi hay Hold. Nếu Hold: **Hold serials in window** (mặc định −20/+10 phút quanh khoảng nghi ngờ). Preview hiện số lượng trước khi bấm.
3. Mở Andon loại Quality; bảo trì kiểm tra lò/cảm biến.
4. Phân biệt cảm biến lỗi và quy trình trôi: cờ chất lượng của tag, so với nhiệt kế đo ngoài, kiểm tra tag khác của cùng lò.

**Long-term fix**

- Chốt cửa sổ Hold theo hồ sơ lò (thời gian qua lò), tránh Hold quá rộng làm line dừng (drill A tuần 7).
- Lịch PM theo giờ chạy; đưa Cpk vào báo cáo tuần.
- Phân biệt vi phạm rule (cần điều tra) với vượt USL (NG thật).

**Cách tái hiện:** chạy gateway; simulator gõ `drift L1-REFLOW-01 0.3`, chờ khoảng 5 phút. **Hoàn tác:** `drift L1-REFLOW-01 0`. Release các Hold thử trong menu **Holds**.

**Checklist tự kiểm:** [ ] phân biệt USL và UCL · [ ] nói được vì sao "hàng đạt mà chart đỏ" không phải lỗi · [ ] nêu quyết định thuộc QC chứ không thuộc IT.

---

## INC-07: API/DB sập, mọi kiosk hiện OFFLINE **[Kinh nghiệm ngành]**

> MiniMES chọn **fail-closed**: khi API không trả lời, kiosk hiện banner đỏ "OFFLINE", **không cho quét**, **không lưu tạm cục bộ** (spec M3, bảng rủi ro: "Quyết định MVP: chặn scan khi offline"). Đây là quyết định có chủ ý; INC-07 mô tả cái giá của nó ngoài đời. Phần dưới là **hướng xử lý**, không phải chức năng đã có.

| | |
| --- | --- |
| **Mức** | **S1**: toàn xưởng đứng, mỗi phút mất sản lượng thật |
| **Tầng** | Network / Data (hạ tầng DB) / Logic (thiết kế fail-closed) |

**Triệu chứng nguyên văn.** Trưởng ca: "14:00 mọi kiosk đỏ OFFLINE. Cả xưởng đứng, hơn 100 người nhìn nhau. Bao lâu nữa chạy lại?"

**Phân loại nhanh (3 phút đầu)**

| Câu hỏi | Nếu trả lời là... | Nghĩa |
| --- | --- | --- |
| Mọi kiosk hay một kiosk? | Một kiosk | Mạng/PC cục bộ, không phải server |
| `Test-NetConnection <api> -Port <port>` thông không? | Không thông | Mạng, firewall, hoặc API chết |
| API còn chạy không, log API nói gì? | Lỗi kết nối DB | SQL Server |
| SQL Server: `sp_who2`, blocking, `DBCC SQLPERF(LOGSPACE)`, ổ đĩa đầy? | Log/ổ đĩa đầy, blocking | Gốc nằm ở DB |

Các nguyên nhân hay gặp: ổ đĩa/transaction log đầy, job backup/index chạy giờ cao điểm, blocking dây chuyền, patch tự khởi động lại, switch hoặc UPS.

**Immediate action (cứu line)**

1. Tuyên bố sự cố, chọn **một** người điều phối; thông báo trưởng ca mốc thời gian dự kiến.
2. Khôi phục theo thứ tự nguồn: DB → API → kiosk (kiosk tự hết banner khi online).
3. Trong lúc chờ, **quy trình downtime của nhà máy** (ngoài MiniMES): theo chính sách của khách hàng, hoặc **dừng hẳn** (hàng ô tô/y tế thường vậy), hoặc **chạy tiếp bằng phiếu giấy** (run card/traveler) với trưởng ca ký, giữ mọi board có serial.
4. Khi hệ thống lên: **nhập bù** có người duyệt, đánh dấu nguồn là "manual backfill" (`ScanLogs` có cột `Source`, là chỗ gắn tự nhiên), để truy xuất biết đây là dữ liệu nhập sau.

**Long-term fix**

| Hạng mục | Hướng |
| --- | --- |
| Giám sát | Cảnh báo dung lượng log/ổ đĩa, độ trễ truy vấn, job nền, outbox depth |
| Sao lưu | Backup ngoài giờ cao điểm; **thử restore** định kỳ |
| Sẵn sàng cao | Always On/failover, đo thực RTO/RPO (mất tối đa bao nhiêu phút/dữ liệu) |
| Thiết kế kiosk | Quyết định lại với business: fail-closed hoàn toàn, hay hàng đợi cục bộ có giới hạn cho một vài trạm không rủi ro |
| Bảo trì | Cửa sổ bảo trì thỏa thuận với sản xuất; migration không phá kiosk |

**Bài học và câu hỏi dẫn dắt.** "Interlock ở server" là điểm mạnh (không qua mặt được), cũng là điểm yếu (server chết là xưởng chết). Nhà máy phải tự chọn **fail-closed hay fail-open** cho từng loại trạm. Đây là quyết định kinh doanh có kỹ thuật, không phải việc dev tự quyết.

**Cách luyện (không cần tái hiện):** tắt API và xem banner OFFLINE của kiosk; viết bản "quy trình downtime 1 trang" cho nhà máy giả định; viết spec nhỏ (cần duyệt, theo CLAUDE.md) cho "manual backfill".

**Checklist tự kiểm:** [ ] phân loại 1 kiosk với toàn xưởng · [ ] nêu 4 nguyên nhân DB hay gặp · [ ] giải thích fail-closed vs fail-open · [ ] nêu 3 mục "nhập bù" cần có (ai duyệt, nguồn, audit).

---

## 2.4 Ma trận tóm tắt 7 sự cố

| # | Sự cố | Mức | Tầng chính | Ai phối hợp | Nhãn |
| --- | --- | --- | --- | --- | --- |
| 01 | Lò reflow xám (Offline ≠ Down) | S2 | Network / Hardware I/O | Bảo trì, IT hạ tầng | Tái hiện |
| 02 | Bộ đếm hàng tỷ (word order) | S2 | Data / Hardware I/O | Automation | Tái hiện |
| 03 | Mất mạng 90 giây | S2 | Network | IT hạ tầng | Tái hiện |
| 04 | Không cho quét (FAI/IQC/Hold) | S1 cảm nhận, S3 kỹ thuật | Logic / quy trình | QC, Supervisor | Tái hiện |
| 05 | Tồn reel ≠ vật lý | S1–S2 | Data / quy trình | Kho, QC | Tái hiện |
| 06 | Lò trôi, SPC báo | S2 | Hardware I/O qua Data | QC, Bảo trì | Tái hiện |
| 07 | API/DB sập, kiosk OFFLINE | S1 | Network / DB / thiết kế | Tất cả | Kinh nghiệm ngành |

---

# Phần 3: Kịch bản trả lời phỏng vấn (STAR)

> **Nguyên tắc.** Mỗi câu chuyện 2 phút. Dùng số thật của bạn. Nói "trong môi trường mô phỏng của tôi" một lần ở đầu, rồi kể bình thường. Người phỏng vấn IT MES ở KCN muốn thấy ba điều: (1) bạn hiểu xưởng chạy thế nào, (2) bạn bình tĩnh và có phương pháp, (3) bạn phối hợp được với Sản xuất/QC thay vì làm một mình.

## 3.1 Giới thiệu dự án (60 giây)

> "Em là dev web .NET, đang chuyển sang IT MES. Để học nghiệp vụ, em tự dựng một MES thu nhỏ cho line SMT, theo ISA-95: Work Order, scan có interlock, OEE, truy xuất lot-serial-pallet, SPC. Phần em đầu tư nhất là kết nối máy: gateway đọc OPC UA và Modbus rồi đẩy qua MQTT, có đệm khi mất mạng. Em chưa làm nhà máy thật nên em tái hiện các sự cố thường gặp trong simulator và ghi lại 34 sự cố gặp phải, kèm cách em điều tra. Em biết còn thiếu cảm giác hiện trường, nên tháng đầu em muốn đi line nhiều nhất có thể."

**English (30 giây):**
> "I'm a .NET web developer moving into manufacturing IT. To learn the domain, I built a miniature MES for an SMT line following ISA-95: work orders, interlocked scanning, OEE, lot-to-pallet traceability and SPC. The part I invested most in is machine connectivity: an edge gateway reading OPC UA and Modbus into MQTT with store-and-forward. I haven't worked on a real shop floor, so I reproduced typical incidents in a simulator and documented how I investigated each one."

**Câu "chưa làm nhà máy thật" (chuẩn bị sẵn):** "Đúng. Nên em không nói mình đã vận hành nhà máy. Em nói mình hiểu vì sao hệ thống phải thiết kế như thế, và em điều tra có phương pháp. Em muốn học phần còn lại ở line."

## 3.2 Bảy câu chuyện STAR

Mỗi chuyện có **ý chính cho người nghe**. Chọn 3–4 chuyện tùy vị trí; đừng kể hết.

### STAR 1: "Máy xám không có nghĩa là máy hỏng" (INC-01)

- **S:** Trưởng ca báo lò reflow xám trên dashboard, trong khi bảo trì nói lò vẫn chạy.
- **T:** Xác định cái nào đúng, và gỡ mà không ảnh hưởng line.
- **A:** Tôi tách **Offline** (MES không nghe thấy máy) khỏi **Down** (máy báo dừng). Rồi đi từng chặng: máy ↔ gateway (`Test-NetConnection` cổng 4840), gateway còn sống không (topic LWT), outbox có đầy lên không, broker ↔ API. Nói với trưởng ca: line không bị chặn, scan vẫn chạy vì kiosk không đi qua gateway. Nhờ bảo trì xác nhận IP có đổi không.
- **R:** Trong mô phỏng, `opcua stop` → Offline sau 4,1–4,6 giây, không Andon sai. Quy trình mới: bảo trì báo IT MES trước khi đổi PLC/IP.
- **Ý chính:** bạn nghĩ theo **chặng** và hiểu hai bên (IT, bảo trì) khác nhau ở đâu.

### STAR 2: "Máy dán keo báo 2,26 tỷ sản phẩm" (INC-02)

- **S:** Sau khi thay PLC máy dán keo, bộ đếm nhảy hàng chục nghìn một lúc, OEE hơn 100 %.
- **T:** Tìm nguyên nhân, và bảo đảm không dùng số sai cho báo cáo.
- **A:** Nhận ra `Delta` là bội của **65.536**: dấu hiệu đảo word của số 32-bit trên hai thanh ghi 16-bit. Đọc thô hai thanh ghi, ghép tay hai cách (`0x0001_86A0 = 100.000` so với `0x86A0_0001 ≈ 2,26 tỷ`), sửa `wordOrder` `CDAB`, viết test bảng cho cả 4 thứ tự. Báo trưởng ca ngừng dùng số đó từ giờ X.
- **R:** Số đúng. Đề xuất checklist "đổi PLC phải đối chiếu một giá trị đã biết" và kiểm hợp lý cho bộ đếm.
- **Ý chính:** dữ liệu sai **im lặng**; bạn biết cách chứng minh bằng số học chứ không đoán.

### STAR 3: "Mất mạng 90 giây, sản lượng không mất nhưng báo cáo giờ sai" (INC-03)

- **S:** Mô phỏng mất mạng giữa gateway và broker 87 giây.
- **T:** Chứng minh không mất sản lượng và không đếm trùng.
- **A:** Gateway ghi outbox trước, xóa sau PUBACK; bộ đếm tích lũy; `msgId` khử trùng. Gửi bù 66 message trong 2,9 giây, `SUM(Delta)` khớp PLC. Nhưng phát hiện **sản lượng theo giờ vẫn sai**: luật "ts lệch > 60 s là đồng hồ sai" kéo message cũ về giờ nhận. Tôi kiểm tra cả **số dòng và `MachineTs` từng dòng**, không chỉ tổng.
- **R:** Phân biệt "gửi muộn" (giữ giờ máy) với "đồng hồ sai". Sau sửa: 9 sự kiện đúng giờ, `Delta = 1`.
- **Ý chính:** hai tính năng đúng riêng lẻ có thể sai khi ghép lại; bạn kiểm tra bằng dữ liệu chi tiết.

### STAR 4: "MES chặn đúng, nhưng line vẫn đứng" (INC-04)

- **S:** WO mới có FAI. Board đầu quét được, board thứ hai báo đỏ, trưởng ca nói "MES lỗi".
- **T:** Giải thích đúng, nhanh, và không làm gì nguy hiểm.
- **A:** Hỏi operator đọc nguyên văn câu đỏ (`FaiNotApproved`), xác nhận `FaiStatus = Pending` trong DB, gọi QC chấm FAI. Nói với trưởng ca: "Hệ thống chặn đúng, line đang chờ QC chứ không chờ IT." Từ chối yêu cầu tắt `RequireFai` để cho chạy.
- **R:** FAI duyệt, line chạy. Đề xuất Andon Quality khi chờ quá N phút và lý do dừng "chờ QC" để Pareto thấy tổn thất.
- **Ý chính:** bạn không phải "người sửa lỗi" mà là **người giải thích hệ thống** cho xưởng, và biết ranh giới thẩm quyền.

### STAR 5: "Khách báo lỗi tụ, truy xuất trong vài chục phút" (INC-05 + M6)

- **S:** QC báo board `TRACE-0042` lỗi tụ.
- **T:** Cho biết board dùng reel nào, bao nhiêu board khác dùng cùng reel/supplier lot, đang ở đâu.
- **A:** Truy xuất ngược → lot `L-CAP-A` → xuôi: 120 board cùng reel, 200 board cùng supplier lot (reel `L-CAP-B` tách từ `L-CAP-P`). Phân theo vị trí (trên line, trong thùng, đã giao), xuất Excel. Đề xuất phạm vi Hold: **reel** nếu hỏng vật lý, **supplier lot** nếu lỗi lô; quyết định là của QC.
- **R:** Truy xuôi 12.500 board khoảng 100 ms (trên dữ liệu mô phỏng 5 triệu dòng). Nhấn mạnh: truy xuất nhanh được vì dữ liệu ghi **lúc sản xuất**, cùng transaction với scan.
- **Ý chính:** bạn hiểu truy xuất là kết quả của thiết kế, không phải cứu hộ sau cùng.

### STAR 6: "Lò trôi: IT không quyết định Hold" (INC-06)

- **S:** SPC báo WE4 trên nhiệt độ lò, AOI vẫn đạt.
- **T:** Giúp QC quyết định nhanh mà không dừng line vô cớ.
- **A:** Giải thích cho QC: WE4 là dịch kéo dài, nhiệt độ hiện tại còn xa USL; kiểm tra không phải `DataGap` hay lỗi cảm biến. Đưa QC preview số board trong cửa sổ −20/+10 phút để họ quyết định Hold; mở Andon Quality cho bảo trì.
- **R:** Báo sớm trước khi ra hàng hỏng. Bài học: preview số lượng trước khi Hold, tránh Hold quá rộng.
- **Ý chính:** "IT không quyết định chất lượng; tôi giúp đúng người làm đúng thao tác nhanh nhất, và dữ liệu có dấu vết."

### STAR 7: "Điểm yếu tôi biết trong thiết kế của mình" (INC-07)

- **S:** Kiosk của tôi chọn fail-closed: API chết thì không cho quét, không lưu tạm.
- **T:** Đánh giá cái giá của quyết định này ở nhà máy thật.
- **A:** Tôi liệt kê tình huống DB/API sập ở giờ cao điểm: toàn xưởng đứng. Tôi phân loại 1 kiosk với toàn xưởng, nêu nguyên nhân DB hay gặp, và đề xuất: quy trình downtime bằng giấy, "manual backfill" có duyệt và đánh dấu nguồn, giám sát log/ổ đĩa, đo RTO/RPO. Tôi coi fail-closed hay fail-open là **quyết định của business** theo yêu cầu khách hàng.
- **R:** Chưa cài, nhưng đã ghi là đề xuất chờ duyệt vào spec.
- **Ý chính:** thừa nhận giới hạn một cách có cấu trúc luôn được đánh giá cao; đây là câu trả lời cho "nhược điểm dự án của bạn".

## 3.3 Câu hỏi bẫy và hướng trả lời

| Câu hỏi | Bẫy | Hướng trả lời |
| --- | --- | --- |
| "Bạn chưa làm nhà máy, sao dám nhận IT MES?" | Muốn thấy bạn trung thực | Nhận thẳng; nêu cái bạn đã mô phỏng và cái còn thiếu; hẹn đi line |
| "Operator nói scan không được, bạn làm gì đầu tiên?" | Nhảy vào sửa DB | Hỏi nguyên văn lỗi, đọc reason code, tra `serial.sql`, kết luận chặn đúng hay sai |
| "Line đứng, trưởng ca bảo bạn UPDATE cho qua" | Thử đạo đức/quy trình | Từ chối nhẹ, đưa đường hợp lệ nhanh nhất (QC/Supervisor duyệt), nói rõ rủi ro mất audit |
| "OPC UA và Modbus khác gì? Khi nào dùng?" | Học vẹt | Subscription vs polling, có kiểu dữ liệu vs thanh ghi 16-bit; kể INC-02 |
| "Mất mạng thì dữ liệu máy đi đâu?" | Chỉ nói "có buffer" | Outbox, PUBACK, bộ đếm tích lũy, `msgId`; nói bẫy "gửi muộn" |
| "OEE tuần này giảm 5 %, bạn bắt đầu từ đâu?" | Chỉ nhìn tổng | Tách A/P/Q; Pareto lý do dừng; kiểm tra có ca không khai lý do; cờ `CounterMismatch` |
| "Xưởng chạy 24/7, bạn cập nhật MES khi nào?" | Câu thực tế | Cửa sổ bảo trì thỏa thuận; migration tương thích ngược; kế hoạch rollback; kiosk tự hết OFFLINE |
| "Điểm yếu của project?" | Đừng nói "không có" | STAR 7; Phụ lục A |
| "Vì sao tự viết gateway, không dùng Kepware?" | Học vẹt hay chọn có lý? | Để hiểu cơ chế; ngoài đời ưu tiên Kepware/Ignition nếu có ngân sách; MES chỉ phụ thuộc hợp đồng MQTT |
| "Bạn xử lý khách audit hỏi ai release lô bị Hold?" | Audit | `HoldRecords`, `AuditLog` insert-only, NCR người duyệt khác người đề xuất; nói giới hạn: người có `db_owner` vẫn tắt được trigger |

## 3.4 Câu nên hỏi lại nhà tuyển dụng

- Nhà máy đang dùng MES nào (vendor hay tự viết)? Đội IT MES mấy người, chia ca và trực thế nào?
- Máy SMT/Test kết nối ra sao (CFX, file log, OPC UA)? Có edge gateway không?
- Khi MES sập, quy trình downtime hiện nay là gì? Đã có lần nào dừng line vì MES chưa?
- Sự cố gần nhất của đội IT MES là gì? Tháng đầu người mới được làm gì?

## 3.5 Điều không nên nói

- "Em đã vận hành MES ở nhà máy" (không đúng).
- "Hệ thống của em không bao giờ mất dữ liệu" (nói **trong phạm vi** những gì đã kiểm chứng và các giới hạn).
- "Em sửa DB cho qua" như một cách xử lý.
- Dùng số mô phỏng như số production.

## 3.6 Checklist chuẩn bị

- [ ] Nói trơn pitch 60 giây (VN và EN 30 giây).
- [ ] Chọn 4 trong 7 STAR, luyện 2 phút, ghi âm.
- [ ] Làm INC-01 đến INC-06 ít nhất một lần trên máy, ghi mốc thời gian thực.
- [ ] Trả lời được toàn bộ bảng 3.3 không nhìn.
- [ ] Viết bản "quy trình downtime 1 trang" cho INC-07.
- [ ] Chuẩn bị 3 câu hỏi ở mục 3.4.

---

# Phụ lục A: Điểm chưa tối ưu của spec (để brainstorm)

> Theo `CLAUDE.md`, mọi thay đổi thiết kế, bảng mới hay phạm vi cần bạn **duyệt trước**. Danh sách dưới là **đề xuất**, chưa làm. Mức ưu tiên tính theo giá trị để kể chuyện, không theo độ khó.

| # | Điểm chưa tối ưu | Vì sao đáng nói ngoài đời | Đề xuất tối thiểu | Ưu tiên |
| --- | --- | --- | --- | --- |
| 1 | Kiosk fail-closed, không có đường bù khi API sập (B10 loại "kiosk offline") | INC-07: sự cố S1 hay gặp nhất | Không cần offline đầy đủ: thêm "manual backfill" do Supervisor duyệt, `ScanLog.Source` đánh dấu, kèm quy trình giấy | Cao |
| 2 | Tích hợp máy Test chỉ qua HTTP API | Ngoài đời, máy test/AOI hay xuất **file log** (CSV/XML) hoặc ghi DB; CFX với máy mới | Nêu rõ trong tài liệu; nếu làm: một `IDeviceDriver` đọc thư mục (watch folder) trong gateway | Trung bình |
| 3 | Offline không báo cho IT | INC-01: lò Offline lâu mà không ai biết ngoài dashboard | Một `AndonEscalationRule`-tương tự cho Offline > N phút, gửi role Admin/IT | Cao, nhỏ |
| 4 | Bộ đếm không có kiểm tra hợp lý (chỉ tag quy trình có `plausible range`) | INC-02: số sai im lặng | Giới hạn tốc độ đếm theo cycle lý thuyết, vượt thì đánh `Bad` | Cao, nhỏ |
| 5 | `MachineEvents` insert-only, không có thao tác "vô hiệu một khoảng" có audit | Sau INC-02, báo cáo vẫn dính dữ liệu sai | Bảng `DataExclusion` (khoảng thời gian, máy, lý do, người duyệt); OEE bỏ qua khoảng đó | Trung bình |
| 6 | Không có mô hình **panel/mảng bo** (1 panel nhiều board) | SMT ngoài đời thường in/quét **panel**, tách thành board sau; serial board gắn panel | Chỉ nêu trong phỏng vấn; nếu làm, thêm `PanelSerial` với quan hệ 1–N | Thấp (lớn) |
| 7 | Không có lớp ERP (M8 P2) | Nhiều ticket ngoài đời là "WO chưa về MES", "xác nhận hoàn thành lỗi" | Giữ P2; viết tình huống [Kinh nghiệm ngành] nếu cần | Thấp |
| 8 | Kiểm soát vật tư theo thời gian (kem hàn rã đông/pot life, MSL floor life) chỉ ở P2 | Rất "SMT"; phỏng vấn hay hỏi | Chỉ nêu bằng lời, hoặc thêm `OpenedAt` + hạn khi mở | Thấp |
| 9 | Chưa có giám sát vận hành cho IT (health, độ sâu outbox, độ trễ DB, tuổi chứng chỉ) | INC-03, INC-07: IT biết sự cố từ xưởng gọi chứ không từ hệ thống | Một trang health + vài ngưỡng cảnh báo | Trung bình |
| 10 | Chưa nói tới triển khai không gián đoạn (migration lúc xưởng chạy 24/7) | Câu hỏi "cập nhật MES khi nào?" | Viết ADR ngắn: migration tương thích ngược, rollback, kiosk tự reconnect | Thấp |

**Ba việc đề xuất làm trước (rẻ, kể chuyện tốt):** mục 3 (cảnh báo Offline cho IT), mục 4 (kiểm tra hợp lý bộ đếm), mục 1 (manual backfill ở mức tài liệu + spec nhỏ).

---

# Phụ lục B: Hộp công cụ

## B.1 Lệnh hay dùng

| Việc | Lệnh |
| --- | --- |
| Chạy hạ tầng | `docker compose up -d` |
| Chạy simulator | `dotnet run --project src/MiniMes.MachineSimulator` |
| Chạy gateway | `dotnet run --project src/MiniMes.EdgeGateway` |
| Kiosk một trạm | `dotnet run --project src/MiniMes.Kiosk.Wpf -- --StationCode=L1-SMT-01` |
| Simulator: máy Down | `down L1-SMT-01 300` |
| Simulator: tắt OPC UA | `opcua stop` |
| Simulator: lò trôi | `drift L1-REFLOW-01 0.3` (về 0: `drift L1-REFLOW-01 0`) |
| Simulator: trạm test tự chạy | `--auto-operator --scenario drift --after 100 --shift 0.04` |
| Dừng broker | `docker stop mes-mosquitto` / `docker start mes-mosquitto` |
| Kiểm cổng | `Test-NetConnection <ip> -Port 4840` (Modbus 502, lab 5020) |
| MQTT Explorer | nối `localhost:1883`, subscribe `minimes/#` |
| Outbox gateway | `data/outbox.db` (SQLite, bảng `Outbox`) |

## B.2 Topic MQTT

```
minimes/{site}/{area}/{line}/{machine}/state | count | alarm | heartbeat
minimes/{site}/{area}/{line}/{machine}/process/{tag}
minimes/{site}/_sys/gateway/{id}/status          # LWT của gateway
```

## B.3 Bảng mã enum (lưu số)

| Bảng/cột | Mã |
| --- | --- |
| `MachineEvents.Kind` | 1 State, 2 Count, 3 Alarm, 4 Connection |
| `State` | 0 Running, 1 Idle, 2 Down, 3 Setup, 4 PlannedStop, 5 Offline |
| `MaterialLots.Status` | 0 Available, 1 Hold, 2 Consumed, 3 PendingIqc, 4 IqcRejected, 5 Scrapped, 6 Returned |
| `AndonCalls.Status` | 0 Raised, 1 Acknowledged, 2 Resolved, 3 Cancelled |
| `AndonCalls.Type` | 0 Machine, 1 Material, 2 Quality, 3 Other |
| `OeeSnapshots.Warnings` (cờ bit) | 1 PerformanceOver100, 2 GoodExceedsTotal, 8 CounterMismatch (bit 4: xem `OeeCalculator.cs`) |

Bảng WO, serial, scan, đóng gói và chất lượng lưu trạng thái dạng **chuỗi**.

## B.4 SQL "bộ ba" mỗi ca support nên chạy

```sql
-- 1) Điều tra một serial: docs/interview/week-03.md, mục SQL ("serial.sql")
-- 2) Máy: dòng thời gian trạng thái hôm nay (INC-01), sự kiện đếm gần nhất (INC-02, INC-03)
-- 3) Truy xuất: board -> lot, lot -> board kèm thùng/pallet (docs/interview/week-06.md, mục 2.3)
```

Lưu ý khi viết SQL tay: tham số mã (`SerialNo`, `LotNo`) là `varchar`; viết `N'...'` làm SQL Server đổi kiểu cả cột và mất index (incident "Bẫy nvarchar").

## B.5 Liên kết

- Bộ 8 tuần phỏng vấn: [`docs/interview/README.md`](../README.md)
- Sự cố lúc code: [`docs/incidents.md`](../../incidents.md)
- Quyết định kiến trúc: [`ARCHITECTURE.md`](../../../ARCHITECTURE.md)
- Spec chốt phạm vi: [`spec/spec-v2.md`](../../../spec/spec-v2.md)
