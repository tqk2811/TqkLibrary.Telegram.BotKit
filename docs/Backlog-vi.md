# Backlog

Việc còn treo và đề xuất của thư viện. Mỗi mục: vấn đề, vị trí, vì sao nên làm, ngày ghi. Xử lý xong thì xoá mục trong cùng commit.

### [Vừa] Lệnh /cmd@BotKhac trong nhóm vẫn bị bot này xử lý

- **Vấn đề**: `ParseCommand` cắt bỏ phần `@botname` nhưng không so với username của bot hiện tại. Trong nhóm có nhiều bot, `/start@OtherBot` cũng chạy handler `/start` của bot này.
- **Vị trí**: `src/TqkLibrary.Telegram.BotKit/BotUpdateDispatcher.cs:413-429`.
- **Vì sao**: sai hành vi Telegram (lệnh có hậu tố chỉ dành cho bot được nhắc), gây trả lời trùng/hành động ngoài ý muốn. Cần lưu username lấy từ `GetMe` và bỏ qua lệnh nhắc bot khác.
- **Ngày ghi**: 2026-11-30

### [Vừa] Token hủy của người gọi đầu tiên hủy luôn lượt start dùng chung

- **Vấn đề**: `Lazy` bọc `StartHostAsync(t, webhookBaseUrl, cancellationToken)` với token của người gọi ĐẦU TIÊN. Người gọi đó hủy thì lượt start (GetMe/SetWebhook) bị hủy, mọi người gọi khác đang chờ cùng Task đều nhận lỗi; trái với chú thích ở dòng 77-80 nói lượt start vẫn chạy tiếp cho người khác. Người gọi sau truyền `webhookBaseUrl` khác cũng bị bỏ qua im lặng.
- **Vị trí**: `src/TqkLibrary.Telegram.BotKit/TelegramBotHostCollection.cs:66-104`.
- **Vì sao**: với auto-start từ webhook, một request bị client ngắt làm hỏng lượt start của các update khác cùng lúc. Nên chạy start với token riêng (vd token sống của collection), mỗi caller chỉ `WaitAsync` bằng token của mình.
- **Ngày ghi**: 2026-11-30

### [Vừa] Polling xoá toàn bộ update đang chờ mỗi lần start

- **Vấn đề**: chế độ polling gọi `DeleteWebhook(dropPendingUpdates: true)` mỗi lần `StartAsync`, kể cả khi restart sau deploy.
- **Vị trí**: `src/TqkLibrary.Telegram.BotKit/TelegramBotHost.cs:88`.
- **Vì sao**: tin nhắn người dùng gửi trong lúc bot tắt bị mất. Nên cho cấu hình qua `TelegramBotKitOptions` (mặc định không drop).
- **Ngày ghi**: 2026-11-30

### [Vừa] Tắt app ở chế độ webhook xoá webhook, làm hỏng auto-start theo yêu cầu

- **Vấn đề**: `TelegramBotHostCollection.DisposeAsync` → `TelegramBotHost.StopAsync` → `DeleteWebhook` cho mọi bot. Sau khi app khởi động lại, Telegram không còn gọi webhook nên đường auto-start qua `IBotTokenResolver` (overload `HandleWebhookUpdateAsync` có `webhookBaseUrl`) không bao giờ được kích hoạt; khi deploy chồng (rolling) instance cũ tắt còn xoá webhook của instance mới.
- **Vị trí**: `src/TqkLibrary.Telegram.BotKit/TelegramBotHost.cs:110-120`, `src/TqkLibrary.Telegram.BotKit/TelegramBotHostCollection.cs:254-260`.
- **Vì sao**: bot im lặng sau restart cho tới khi có người gọi start thủ công. Nên tách "dừng xử lý" khỏi "xoá webhook trên Telegram" (dispose không xoá webhook, hoặc có option).
- **Ngày ghi**: 2026-11-30

### [Thấp] StartAsync lỗi giữa chừng để lại trạng thái dở

- **Vấn đề**: `_dispatcher` được gán trước `SetWebhook`/`DeleteWebhook`, `_cts` tạo trước `DeleteWebhook`. Bước sau ném lỗi thì `IsRunning = false` nhưng `ProcessUpdateAsync` vẫn chạy được, `_cts` không bị dispose (lần start sau tạo cái mới đè lên).
- **Vị trí**: `src/TqkLibrary.Telegram.BotKit/TelegramBotHost.cs:61-99`, `src/TqkLibrary.Telegram.BotKit/TelegramBotHost.cs:231-236`.
- **Vì sao**: rò `CancellationTokenSource` và xử lý update cho bot chưa start xong.
- **Ngày ghi**: 2026-11-30

### [Thấp] Scope DI dispose đồng bộ

- **Vấn đề**: dispatcher dùng `using IServiceScope scope = _serviceProvider.CreateScope()` (dispose đồng bộ). Service scoped chỉ cài `IAsyncDisposable` sẽ làm `Dispose` ném `InvalidOperationException`; service cài cả hai thì bị dispose đồng bộ.
- **Vị trí**: `src/TqkLibrary.Telegram.BotKit/BotUpdateDispatcher.cs:109`, `src/TqkLibrary.Telegram.BotKit/BotUpdateDispatcher.cs:145`.
- **Vì sao**: nên dùng `await using AsyncServiceScope scope = _serviceProvider.CreateAsyncScope()` (net6+).
- **Ngày ghi**: 2026-11-30

### [Thấp] ParseCommand chỉ tách tham số theo dấu cách

- **Vấn đề**: chỉ tìm ký tự space; `/cmd` + xuống dòng + nội dung, hoặc `/cmd` + tab, thì cả chuỗi thành tên lệnh, không khớp handler.
- **Vị trí**: `src/TqkLibrary.Telegram.BotKit/BotUpdateDispatcher.cs:416`.
- **Vì sao**: người dùng xuống dòng sau lệnh là chuyện thường; nên tách theo mọi khoảng trắng. Kèm test trong `DispatcherTests`.
- **Ngày ghi**: 2026-11-30
