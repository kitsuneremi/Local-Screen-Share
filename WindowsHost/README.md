# RemoteView Windows Host

Ứng dụng WinForms .NET 8 cấu hình Virtual Display Driver đã được Microsoft ký, nhận cấu hình từ Android và stream virtual display qua TCP.

## Build

```powershell
dotnet build RemoteView.Host.csproj -c Release
```

## Chạy

1. Cài Virtual Display Driver bằng `VirtualDriver\Install.ps1`.
2. Mở host; host quảng bá bằng multicast và giữ Virtual Display Driver ở trạng thái tắt.
3. Android chọn resolution/fps và chạm host.
4. Host cập nhật XML và bật driver để áp dụng cấu hình.
5. Android kết nối TCP 5003; Host chụp virtual display và gửi JPEG frame.

## Khởi động và vòng đời driver

- Host có tùy chọn `Khởi động cùng Windows` trong giao diện và tray.
- Khi khởi động cùng Windows, host chạy ngầm và chỉ bật Virtual Display Driver sau khi nhận cấu hình từ Android.
- Host tắt driver khi Android ngắt kết nối hoặc khi ứng dụng đóng.
