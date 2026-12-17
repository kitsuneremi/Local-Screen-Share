# RemoteView Windows Host

Ứng dụng WinForms .NET 8 cấu hình Virtual Display Driver đã được Microsoft ký, nhận cấu hình từ Android và stream virtual display qua TCP.

## Build

```powershell
dotnet build RemoteView.Host.csproj -c Release
```

## Chạy

1. Cài và mở Host; bộ cài không khởi động Virtual Display Driver.
2. Host quảng bá bằng multicast và chờ Android.
3. Khi Android kết nối, Host cài driver nếu cần, bật virtual display theo resolution/fps đã nhận và stream qua TCP 5003.
4. Khi Android ngắt kết nối, Host đặt số virtual display về 0.

Host version: `1.2.0`. Host xác nhận yêu cầu `RVCONFIG` theo request ID để Client chỉ mở video sau khi cấu hình được nhận; các lần retry cùng request ID không áp dụng cấu hình lặp lại. Khi FFmpeg có `ddagrab`, Host thử DXGI Desktop Duplication trực tiếp sang NVENC, có vẽ con trỏ chuột; nếu virtual display không được DXGI hỗ trợ thì fallback sang GDI/NVENC (cũng có vẽ con trỏ), sau đó JPEG khi NVENC không khả dụng. FFmpeg không được đóng gói cùng ứng dụng. NVENC dùng tune `ull`, delay/lookahead bằng 0 và một surface để hạn chế frame tồn đọng; DXGI giảm bước copy qua CPU. Thanh chất lượng chỉ điều chỉnh mức nén, không đảm bảo tăng FPS. Host hiển thị các địa chỉ IPv4 đang hoạt động, có checkbox bật/tắt startup trong `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`, và lưu log kết nối/ngắt kết nối tại `%ProgramData%\RemoteView\host.log`. Đóng cửa sổ cho phép thu xuống khay hoặc thoát, có thể ghi nhớ lựa chọn. Mutex toàn máy chặn chạy nhiều instance. Driver được cài theo yêu cầu kết nối; khi chạy file Host độc lập, đặt `Install-Driver.ps1` cạnh file EXE. Cấu hình cài đặt không tạo monitor; khi gặp UMDF Code 43, script khôi phục VDD về 1920x1080@60 nhưng giữ monitor tắt cho đến khi Host áp dụng cấu hình client. Lỗi ghi tại `%ProgramData%\RemoteView\driver-install-details.log`.
