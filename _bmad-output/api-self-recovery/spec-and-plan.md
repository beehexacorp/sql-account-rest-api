# API tự phục hồi: spec và kế hoạch

Trạng thái: ĐÃ DUYỆT ngày 2026-12-31. Q1-Q4 theo đề xuất; Q5: dùng máy Windows hiện có, được phép cài thêm Firebird server.
Base: `origin/dev` @ `85991b3`. Nhánh mới: `feature/api-self-recovery` (tách khỏi troubleshooter).
Repo công khai, nên file này không ghi tên hay dữ liệu khách hàng.

## 1. Mục tiêu

Khi kết nối database của SQL Account bị đứt, API tự nối lại, không cần người khởi động lại.
Không bao giờ tạo chứng từ trùng, và không đóng SQL Account khi có người đang dùng.

Ngoài phạm vi: tự gửi lại lệnh ghi, sửa file database, đổi mật khẩu, gửi cảnh báo, chống trùng bằng khóa idempotency.

## 2. Điều đã xác minh trong code

| # | Sự thật | Nguồn | Hệ quả |
|---|---|---|---|
| F1 | API giữ một phiên SQL Account dùng chung và chỉ hỏi `IsLogin` | `Core/SqlAccountFactory.cs:14-21` | Phiên có thể hỏng mà không bị thay |
| F2 | COM không trả lời trong 5 giây, hoặc `IsLogin` false: API đóng MỌI tiến trình SQLACC | `SqlAccountFactory.cs:18-26`, `SystemHelper.EndProcess` | Người đang nhập liệu có thể mất dữ liệu chưa lưu |
| F3 | Không có khóa hay giới hạn nào quanh phiên dùng chung | `SqlAccountFactory.cs`, `Program.cs` (singleton) | Một request có thể đóng SQLACC khi request khác đang lưu |
| F4 | Đăng nhập lại thất bại thì request sau lại đóng và mở SQLACC, không giới hạn số lần | `SqlAccountFactory.cs:14-47` | Khi database hỏng lâu, API đóng và mở SQLACC liên tục |
| F5 | Bốn đường ghi: thêm, sửa, transfer, payment. Mỗi đường gọi `Save()` một lần | `SqlAccountBizObjectsHelper.cs`, `SqlAccountCustomersHelper.cs` | Lỗi trước `Save()`: chưa lưu. Lỗi từ `Save()` trở đi: không biết đã lưu chưa |
| F6 | Transfer và payment đọc dữ liệu trước rồi mới ghi | như trên | Không được đổi phiên ở lệnh đọc nằm giữa một thao tác ghi |
| F7 | `/api/biz-objects/query` nhận SQL tùy ý; khi `limit <= 0` câu SQL được chạy nguyên văn | `SqlAccountORM.cs`, `AsIterator` | Chỉ thử lại khi câu lệnh bắt đầu bằng `SELECT` hoặc `WITH` |
| F8 | Lỗi trả về luôn là HTTP 400 kèm thông báo | `Program.cs`, các controller | Đổi sang 5xx có thể làm bên gọi tự gửi lại lệnh ghi |
| F9 | CLI tạo Windows service `start= auto`, không đặt hành động khi service chết | repo `sql-account-cli`, `lib/windowsServiceDeployment.js` | API crash thì nằm im tới lần khởi động máy sau |

## 3. Điều CHƯA biết, phải thử trước

H1: khi kết nối Firebird đứt, `IsLogin` vẫn trả `true`, nên API dùng mãi phiên hỏng.

| # | Câu hỏi | Vì sao quan trọng |
|---|---|---|
| U1 | H1 có đúng không | Nếu sai thì nguyên nhân ở chỗ khác, và Epic 2 phải xem lại |
| U2 | Tạo lại COM và đăng nhập lại có đủ không, hay phải đóng tiến trình SQLACC | Quyết định mức nối lại ở 4.2 |
| U3 | COM gắn vào SQL Account người dùng đang mở, hay mở tiến trình riêng | Quyết định có thể đóng tiến trình nào |
| U4 | Câu lỗi và mã lỗi chính xác khi đứt kết nối | Danh sách nhận diện lỗi ở 4.1 |

Máy test hiện tại dùng Firebird nhúng nên không trả lời được. Chủ máy đã đồng ý cài thêm Firebird server trên máy đó; chỉ dùng database thử.

## 4. Thiết kế

### 4.1 Nhận diện lỗi mất phiên

Chỉ hai nhóm được coi là mất phiên: lỗi kết nối Firebird (ví dụ `Error writing data to the connection`) và lỗi COM mất tiến trình (ví dụ RPC server unavailable).
Sai SQL, thiếu trường, sai mật khẩu, hết license: không nối lại. Lỗi lạ: không nối lại, chỉ ghi log.

### 4.2 Nối lại theo mức

| Mức | Làm gì | Khi nào |
|---|---|---|
| 1 | Bỏ đối tượng COM, tạo mới, đăng nhập bằng thông tin đã lưu, chạy một câu đọc nhỏ để kiểm tra | Luôn thử trước |
| 2 | Đóng tiến trình SQLACC do chính API mở, rồi làm lại mức 1 | Mức 1 không đủ, và tiến trình đó không có cửa sổ người dùng |
| Dừng | Báo lỗi, nhờ người đóng SQL Account | Không chắc tiến trình là của API, hoặc có người đang mở |

Không gọi `Logout()` khi nối lại, vì chưa biết nó ảnh hưởng thế nào tới SQL Account đang mở.

**Ngoại lệ về cửa sổ (chủ máy duyệt 2027-01-01).** SQLACC do API làm bật lên (đúng PID và giờ bắt đầu đã ghi, cùng session) được tắt dù còn cửa sổ, khi và chỉ khi chính phiên của nó đã trả lỗi chứng minh kết nối database đã mất. Hết giờ chờ, treo, đăng xuất hay đổi công ty không phải bằng chứng đó; khi ấy quy tắc cửa sổ giữ nguyên. SQL Account do người dùng mở không bao giờ bị tắt. Rủi ro đã chấp nhận: người nhập dở trong cửa sổ đó mất phần chưa lưu.

### 4.3 Đọc và ghi

| Thao tác | Khi mất phiên | Trả về cho bên gọi |
|---|---|---|
| Đọc | Nối lại, thử lại đúng 1 lần | Kết quả bình thường, hoặc `DB_CONNECTION_LOST` |
| Ghi, lỗi trước `Save()` | Nối lại cho lần sau, không thử lại | `WRITE_NOT_SAVED`: chưa lưu, có thể gửi lại |
| Ghi, lỗi từ `Save()` trở đi | Nối lại cho lần sau, không thử lại | `WRITE_RESULT_UNKNOWN`: phải kiểm tra chứng từ trước khi gửi lại |

Cả thao tác ghi, gồm các lệnh đọc bên trong nó, là một đơn vị. Không nối lại giữa chừng.

### 4.4 Nhiều request cùng lúc

- Các request vẫn chạy song song như hiện nay.
- Nối lại phải chờ các thao tác đang chạy xong. Quá 30 giây thì bỏ lần nối lại đó và báo lỗi.
- Mỗi phiên có một số thứ tự. Nhiều request cùng gặp một phiên hỏng thì chỉ nối lại một lần.

Khóa này cần thiết vì F3: nếu không có, việc nối lại có thể cắt ngang một `Save()` đang chạy.

### 4.5 Giới hạn

Nối lại thất bại thì chờ 5, 15, 30, rồi 60 giây trước lần sau. Trong lúc chờ, request nhận lỗi ngay, không đóng hay mở SQLACC.
Sai mật khẩu: dừng tự đăng nhập tới khi có người đăng nhập lại, để tránh khóa tài khoản.

### 4.6 Phản hồi và log

- Giữ HTTP 400 và các trường hiện có. Thêm trường `errorCode`.
- Mỗi lần nối lại ghi một dòng log: mã lý do, mức, kết quả, thời gian. Không ghi mật khẩu hay SQL.
- Có công tắc `Recovery:Enabled` trong `appsettings.json` để tắt nhanh.
- Nội dung và query của `POST /api/app/login` không bao giờ được ghi vào log (chủ máy duyệt 2027-01-01, sau khi bài thử Windows cho thấy log có mật khẩu). Áp dụng cả khi tắt tự phục hồi. Log cũ không bị sửa.

### 4.7 Khi cả tiến trình chết

| Thành phần | Việc | Ở đâu |
|---|---|---|
| API chạy bằng Scheduled Task (cách đang dùng) | Thêm trigger lặp 2 phút với `IgnoreNew`; `RestartCount` của task không bật lại chương trình đã chạy rồi chết (thử 2027-01-01) | cấu hình task trên máy, người quản trị tự làm |
| API chạy dạng Windows service | Tự bật lại sau 1 phút, bằng `sc.exe failure` | cấu hình service; repo `sql-account-cli` không còn dùng (chủ máy, 2027-01-01) |
| API chạy tay hoặc WindowsStartup | Không tự bật lại được; tài liệu khuyên chuyển sang service hoặc IIS | tài liệu |
| Firebird server | Đặt tự bật lại trong Windows Services | tài liệu, người quản trị tự làm |

## 5. Câu hỏi cần quyết định

| # | Câu hỏi | Đề xuất | Vì sao |
|---|---|---|---|
| Q1 | Có người đang mở SQL Account mà phiên bị treo hoặc hỏng thì sao | Không đóng; báo lỗi rõ | Tránh mất dữ liệu đang nhập. Đổi lại: API chờ tới khi người đó đóng SQL Account. Đây là thay đổi so với F2 |
| Q2 | Mã HTTP khi mất kết nối | Giữ 400, thêm `errorCode` | 5xx có thể khiến bên gọi tự gửi lại và tạo hóa đơn trùng |
| Q3 | Bật mặc định không | Bật, sau khi thử đạt trên máy có Firebird server; có công tắc tắt | Người dùng không phải cấu hình gì |
| Q4 | Có sửa luôn repo `sql-account-cli` để service tự bật lại không | Có, bằng PR riêng | Thiếu nó thì API crash vẫn nằm im |
| Q5 | Máy test có Firebird server lấy ở đâu | Quyết định: máy Windows hiện có, cài thêm Firebird server | Không thử trên máy khách |

## 6. Kế hoạch

### Epic 1: Thử giả thuyết
| Story | Kết quả | Tiêu chí nghiệm thu |
|---|---|---|
| 1.1 Tạo lại lỗi | Trả lời U1 đến U4 bằng một bài thử nhỏ | Khởi động lại Firebird, ghi `IsLogin`, câu lỗi, PID; thử mức 1 rồi mức 2; chỉ dùng database thử |

### Epic 2: Nối lại trong API
| Story | Kết quả | Tiêu chí nghiệm thu |
|---|---|---|
| 2.1 Nhận diện lỗi | Phân biệt mất phiên với lỗi khác | Đúng các câu lỗi thu ở 1.1; sai SQL và sai mật khẩu không gây nối lại |
| 2.2 Quản lý phiên | Nối lại an toàn, có giới hạn | 10 request cùng lỗi: nối lại đúng 1 lần; không cắt ngang thao tác đang chạy; lỗi kéo dài không đóng mở SQLACC liên tục |
| 2.3 Lệnh đọc | Thử lại đúng 1 lần | Đứt một lần: bên gọi nhận kết quả; đứt tiếp: nhận lỗi, không lặp |
| 2.4 Lệnh ghi | Không gửi lại, báo rõ trạng thái | `Save()` được gọi tối đa 1 lần cho mỗi request ở cả bốn đường ghi; đúng mã trước và sau `Save()` |
| 2.5 Bảo vệ SQL Account đang mở | Không đóng tiến trình của người dùng | Có cửa sổ người dùng: PID không đổi, API báo lỗi rõ |

### Epic 3: Tiến trình và kiểm chứng
| Story | Kết quả | Tiêu chí nghiệm thu |
|---|---|---|
| 3.1 Service tự bật lại | Đổi trong `sql-account-cli` | Đóng đột ngột API: Windows bật lại; dừng có chủ đích: không bật lại |
| 3.2 Thử trên Windows | Bằng chứng từ troubleshooter | Khởi động lại Firebird: API tự hồi phục; sự cố trong troubleshooter tự đóng; không có chứng từ trùng |
| 3.3 Tài liệu | Mô tả `errorCode` và cách bên gọi xử lý | Người dùng chạy `/document-feature` |

Thứ tự: 1.1, 2.1, 2.2, 2.5, 2.3, 2.4, 3.1, 3.2, 3.3.
Trong lúc chờ máy test, có thể làm 2.2, 2.3, 2.4 bằng đối tượng giả. Mức 2 và danh sách lỗi cuối cùng phải chờ 1.1.

## 7. Rủi ro

| Rủi ro | Cách giảm |
|---|---|
| H1 sai | Story 1.1 đứng đầu; không phát hành Epic 2 trước khi có kết quả |
| `SELECT` gọi một stored procedure có ghi dữ liệu, rồi bị chạy lại | Hiếm; ghi rõ trong tài liệu |
| Bên gọi bỏ qua `errorCode` và tự gửi lại lệnh ghi | Tài liệu nói rõ; kiểm tra phía HexaSync trước khi phát hành |
| Không phân biệt được tiến trình của API với của người dùng | Mặc định không đóng |
