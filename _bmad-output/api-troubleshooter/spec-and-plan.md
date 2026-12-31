# SQL Account API troubleshooter: spec và kế hoạch

Trạng thái: ĐÃ DUYỆT ngày 2026-12-31. Người dùng chọn đúng đề xuất cho cả Q1-Q6.
Base: `origin/dev` @ `85991b3`. Nhánh: `feature/api-troubleshooter`.
Repo có thể công khai, nên file này không ghi tên khách hàng.

## 1. Mục tiêu

Khi API lỗi, một người không chuyên mở báo cáo và biết ngay bốn điều: tầng nào hỏng, từ lúc nào, bằng chứng gì, và cần làm gì.
Lỗi lúc có lúc không, nên tool phải tự ghi lại diễn biến quanh thời điểm hỏng.

Ngoài phạm vi: tự sửa, tự khởi động lại, gửi lại lệnh ghi, sửa code API.

## 2. Điều đã xác minh trong code (nhánh dev)

| # | Sự thật | Nguồn | Hệ quả cho thiết kế |
|---|---|---|---|
| F1 | `GetInstance()` chỉ hỏi `IsLogin`, không kiểm tra kết nối DB | `Core/SqlAccountFactory.cs:14-25` | Session DB có thể chết mà API vẫn dùng lại mãi |
| F2 | Khi COM không trả lời trong 5 giây hoặc `IsLogin` false, API kết thúc MỌI tiến trình SQLACC trên máy | `SqlAccountFactory.cs:22-25`, `SystemHelper.EndProcess` | Gọi thử API không phải lúc nào cũng "chỉ đọc" |
| F3 | Khi chưa có instance, `GetInstance()` tự mở SQLACC và đăng nhập | `SqlAccountFactory.cs:29-47` | `GET /api/app/info` cũng có tác dụng phụ này |
| F4 | `/api/app/info` gọi GitHub API mỗi lần | `Helpers/SqlAccountAppHelper.cs` (`GetReleaseInfo`) | Không dùng làm health check |
| F5 | Mọi exception thành HTTP 400 `{"errorMessage"}` | `Program.cs`, `UseExceptionHandler` | Phải phân loại theo nội dung lỗi, không theo mã HTTP |
| F6 | Log ghi nguyên request và response | `RequestResponseLoggingMiddleware.cs` | Không chép nguyên log vào báo cáo |
| F7 | Log theo giờ, không đặt giới hạn giữ file; mặc định của Serilog.Sinks.File 6.0.0 là 31 file | `Program.cs`, XML doc của package | Log chỉ còn khoảng 31 giờ có traffic; tool phải tự lưu bằng chứng |
| F8 | `log.txt` là đường dẫn tương đối | `Program.cs` | Chạy dạng Windows service thì thư mục làm việc mặc định là `C:\Windows\System32`; phải dò nhiều nơi |
| F9 | Việc kết thúc SQLACC chỉ ghi ra Console | `SystemHelper.cs` | Tool phát hiện bằng PID và giờ khởi động của tiến trình |
| F10 | Có 3 kiểu cài: IIS, WindowsService, WindowsStartup | repo `sql-account-cli`, `lib/deploy.js` | Dò cả ba |
| F11 | API tự cập nhật bằng asset đầu tiên có đuôi `win-x64.zip` | `Helpers/GithubHelper.cs` | File phát hành của tool KHÔNG được có đuôi đó |

Chưa biết, và tool không được giả định: tên service Firebird, cổng thực tế, DB nằm cùng máy hay máy khác, giao thức kết nối, kiểu cài API.
Wiki cũ của hãng (2019-2022) nói cổng mặc định 3050, thư mục `C:\estream\SQLAccounting\DB` và `\Share`. Đây chỉ là gợi ý để dò.

## 3. Giả thuyết cần kiểm chứng

H1: kết nối Firebird của SQLACC bị đứt và API giữ mãi session hỏng.

| Quan sát | Kết luận |
|---|---|
| API lỗi kết nối, Firebird trả lời, Firebird khởi động SAU SQLACC | H1 được xác nhận; nguyên nhân là Firebird khởi động lại |
| API lỗi kết nối, Firebird trả lời, SQLACC không còn kết nối TCP nào tới Firebird | H1 rất có khả năng; tìm nguyên nhân ở mạng, sleep, firewall |
| API lỗi kết nối, Firebird không trả lời | H1 bị bác bỏ: chính database đang hỏng |
| API lỗi kết nối, Firebird trả lời, SQLACC vẫn có kết nối TCP | Chưa đủ bằng chứng; báo `UNKNOWN` kèm dữ liệu |

Dòng 2 chỉ dùng khi đã từng thấy SQLACC kết nối TCP. Nếu DB dùng kết nối nội bộ không qua TCP, tool phải nói là không kiểm tra được.

## 4. Thiết kế

Một file `SqlAccountTroubleshooter.exe` riêng, không cần cài .NET, nằm ngoài tiến trình API.

| Lệnh | Tác dụng |
|---|---|
| (bấm đúp) | In bảng trạng thái từng tầng trong cửa sổ lệnh, tự kiểm tra lại mỗi 60 giây đến khi đóng cửa sổ hoặc Ctrl+C |
| `check` | Kiểm tra một lần, in bảng trạng thái. Chỉ ghi file HTML khi có `--out <file>` |
| `watch` | Theo dõi liên tục; đây là thứ service chạy |
| `install` / `uninstall` | Cài hoặc gỡ service theo dõi (cần Administrator) |
| `export` | Tạo file zip đã che dữ liệu để gửi đi |

### 4.1 Các tầng kiểm tra

| Tầng | Cách kiểm tra (chỉ đọc) |
|---|---|
| Tunnel | Trạng thái service và tiến trình `cloudflared` |
| API | Tiến trình, service hoặc app pool; `GET /swagger/index.html` (không chạm COM) |
| SQLACC | PID, giờ khởi động, số tiến trình, có treo không |
| COM | Chỉ đọc registry xem `SQLAcc.BizApp` đã đăng ký. KHÔNG tạo object COM |
| Đăng nhập | Suy từ lỗi trong log API. KHÔNG đọc `credentials.enc` |
| Session DB của API | Kết quả các truy vấn thật trong log API; bảng kết nối TCP của SQLACC |
| Firebird độc lập | Service, giờ khởi động, cổng; chỉ khi có sự cố mới bắt tay giao thức (không cần mật khẩu) |
| Máy chủ | Ổ đĩa, RAM, uptime, sleep, reboot, Windows Update |
| Nhật ký | Windows Event Log và `firebird.log` quanh giờ hỏng |

Bắt tay thành công chứng minh Firebird trả lời, chưa chứng minh file DB mở được. Báo cáo phải ghi rõ điều đó.

### 4.2 Theo dõi

- Mỗi 30 giây ghi một mẫu nhỏ, giữ trong vòng đệm.
- Đọc tiếp log API khi có dòng mới.
- Mở sự cố khi có 3 phản hồi lỗi kết nối liên tiếp, hoặc khi service hay tiến trình bắt buộc biến mất quá 60 giây.
- Khi mở sự cố: lưu 60 phút trước, chụp mọi tầng ngay lập tức, ghi tiếp 15 phút sau.
- Khi có truy vấn thành công trở lại: đóng sự cố, ghi giờ và điều gì vừa đổi (ví dụ SQLACC có PID mới).
- Mỗi mốc ghi giờ máy chủ kèm UTC offset.
- Sự cố lưu ở `C:\ProgramData\SqlAccountTroubleshooter`, chỉ Administrators và SYSTEM đọc được, giữ 30 ngày, tối đa 200 MB.

Chế độ thụ động chỉ phát hiện lỗi khi có request thật. Nếu không có request, báo cáo ghi "không có traffic", không ghi "khỏe".

### 4.3 Mã chẩn đoán

`TUNNEL_DOWN`, `API_PROCESS_DOWN`, `API_NOT_RESPONDING`, `COM_NOT_REGISTERED`, `SQLACC_NOT_RUNNING`, `SQLACC_HUNG`, `LOGIN_INVALID`, `DB_SESSION_STALE`, `FIREBIRD_DOWN`, `FIREBIRD_PORT_UNREACHABLE`, `REQUEST_ERROR_ONLY`, `NO_TRAFFIC`, `UNKNOWN`.

Nguyên nhân kích hoạt ghi riêng: `FIREBIRD_RESTARTED`, `HOST_REBOOTED`, `HOST_SLEPT`, `WINDOWS_UPDATE`, `APP_POOL_RECYCLED`, `DISK_FULL`, `MEMORY_LOW`, `TRIGGER_UNKNOWN`.

Mỗi kết luận có mức: Xác nhận, Có khả năng, Chưa rõ. `REQUEST_ERROR_ONLY` dùng khi vài request sai nhưng request khác vẫn chạy.

### 4.4 Báo cáo và bảo mật

Báo cáo gồm: một câu kết luận, tầng hỏng, giờ bắt đầu và kết thúc, bằng chứng, việc nên làm, dòng thời gian, và những gì không kiểm tra được.

Từ log API chỉ lấy các trường được phép: giờ, method, path đã bỏ giá trị, mã HTTP, thông báo lỗi đã che. Không lưu body, query string, câu SQL, tên máy hay tên user. Không dùng cách "chép hết rồi xóa".

## 5. Câu hỏi cần quyết định

| # | Câu hỏi | Đề xuất | Vì sao |
|---|---|---|---|
| Q1 | Dạng tool | File exe riêng | API chết thì tool vẫn sống; dễ kiểm thử hơn PowerShell |
| Q2 | Theo dõi liên tục | Có, bằng Windows service, vẫn chạy tay được | Lỗi lúc có lúc không, và log API chỉ giữ khoảng 31 giờ |
| Q3 | Gọi thử truy vấn qua API | Mặc định tắt; có cờ `--probe-query` khi chạy tay | F2 và F3: lời gọi thử có thể đóng SQLACC đang mở |
| Q4 | Đăng nhập thử Firebird | Không, ở bản đầu | Không cần giữ mật khẩu DB; bắt tay và bảng TCP đủ để thử H1 |
| Q5 | Đưa báo cáo tới người dùng | HTML và zip tại máy chủ; cảnh báo tự động để bản sau | Chưa gửi dữ liệu khách ra ngoài; cần chọn kênh nếu muốn |
| Q6 | Nút khởi động lại hoặc tự kết nối lại | Không, tách thành việc riêng trong API | Nên có bằng chứng trước; gửi lại lệnh ghi có thể tạo hóa đơn trùng |

Mặc định kỹ thuật, không cần trả lời: .NET 10 đóng gói kèm runtime, vì .NET 8 hết hỗ trợ từ 10/11/2026. API vẫn giữ .NET 8. Báo cáo bằng tiếng Việt và tiếng Anh.

> Thay đổi 31/12/2026, theo yêu cầu của người dùng: trạng thái được in ngay trong Command Prompt, không tự tạo trang HTML (story 1.5). HTML vẫn có trong zip của `export`. Phần này thay cho Q5 ở lệnh `check`.

## 6. Kế hoạch

### Epic 1: Kiểm tra một lần
| Story | Kết quả | Tiêu chí nghiệm thu |
|---|---|---|
| 1.1 Bộ luật chẩn đoán | Dữ liệu đầu vào cho ra mã, mức tin cậy, việc nên làm | Đúng mọi dòng ở mục 3; ca thật đã ẩn danh; thiếu dữ liệu thì ra `UNKNOWN` |
| 1.2 Đọc log API | Danh sách request và lỗi đã che | Mật khẩu, SQL, dữ liệu khách giả không xuất hiện ở đầu ra; đọc được khi API đang ghi |
| 1.3 Thu thập trên Windows | Dữ liệu mọi tầng ở 4.1 | Một tầng lỗi hay thiếu quyền không làm hỏng tầng khác; mỗi bước có timeout |
| 1.4 Báo cáo và `export` | HTML, zip | Người không chuyên đọc câu đầu là hiểu; zip không có dữ liệu bị cấm |
| 1.5 Trạng thái trong cửa sổ lệnh | Bảng trạng thái từng tầng | Mỗi tầng có nhãn OK, WARN, FAIL hoặc ??; không kiểm tra được thì là ??, không bao giờ là OK; không tạo file; đọc được khi không có màu |

### Epic 2: Theo dõi liên tục
| Story | Kết quả | Tiêu chí nghiệm thu |
|---|---|---|
| 2.1 Vòng đệm và phát hiện sự cố | Hồ sơ trước, trong, sau sự cố | Phát lại ca thật: mở đúng một sự cố, đóng đúng giờ |
| 2.2 Service và lưu trữ | `install`, `uninstall`, giới hạn dung lượng | Cài, chạy, gỡ sạch trên Windows; tắt API thì tool vẫn chạy |

### Epic 3: Đóng gói
| Story | Kết quả | Tiêu chí nghiệm thu |
|---|---|---|
| 3.1 Kiểm thử trên Windows trong CI | Workflow cho PR | Dùng service Firebird thật trên runner: dừng, chạy lại, và một tiến trình giả giữ kết nối cũ |
| 3.2 Phát hành và tài liệu | File `.exe` trong release, tài liệu ở `docs/` | Tên file không có đuôi `win-x64.zip`; người dùng chạy `/document-feature` |

Thứ tự: 1.1, 1.2, 1.3, 1.4, 1.5, 3.1, 2.1, 2.2, 3.2.

## 7. Kiểm thử được gì, không được gì

- Trên máy Linux này: bộ luật, đọc log, che dữ liệu, báo cáo, phát lại sự cố.
- Trên Windows runner: service, Event Log, bảng TCP, Firebird thật.
- KHÔNG kiểm thử được ở cả hai nơi: SQLACC thật, COM thật, cài đặt thật của khách. Cần một máy Windows thử nghiệm có SQL Account trước khi đưa cho khách.
