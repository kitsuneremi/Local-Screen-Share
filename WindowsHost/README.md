# RemoteView Windows Host

Ứng dụng WinForms .NET 8 cấu hình Virtual Display Driver đã được Microsoft ký, nhận cấu hình từ Android và stream virtual display qua TCP.

## Build

```powershell
dotnet build RemoteView.Host.csproj -c Release
```

## Chạy

1. Cài Virtual Display Driver bằng `VirtualDriver\Install.ps1`.
2. Mở host; host ghi `C:\VirtualDisplayDriver\vdd_settings.xml`, restart driver và quảng bá bằng multicast.
3. Android chọn resolution/fps và chạm host.
4. Host cập nhật XML và restart driver để áp dụng cấu hình.
5. Android kết nối TCP 5003; Host chụp virtual display và gửi JPEG frame.
