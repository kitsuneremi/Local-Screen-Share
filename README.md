# RemoteView

RemoteView tạo một virtual display Windows trên mạng LAN. Host Windows cấu hình Virtual Display Driver của VirtualDrivers (MikeTheTech); Android tự đọc độ phân giải vật lý/tần số quét của màn hình, tìm host và chạm host để cấu hình monitor theo đúng thông số Android.

## Thành phần

- `VirtualDriver`: script cài/gỡ/restart Virtual Display Driver đã được Microsoft ký.
- `WindowsHost`: C# WinForms ghi cấu hình Virtual Display Driver, chụp virtual display, mã hóa H.264 bằng NVIDIA NVENC khi client hỗ trợ và FFmpeg sẵn có; tự fallback JPEG nếu không có.
- `AndroidClient`: Kotlin app tìm host bằng multicast/broadcast, tự đọc physical resolution/fps, gửi cấu hình và giải mã H.264 bằng MediaCodec.
- `Installer`: Inno Setup package cài WindowsHost; virtual display chỉ được kích hoạt theo yêu cầu kết nối.

## File đã build

- Windows installer: `dist\Installer\RemoteView-Setup-1.2.0.exe`
- Android APK: `dist\AndroidClient\RemoteView.apk` (Client 1.2.0)
- Windows standalone: `dist\WindowsHost\RemoteView.Host-1.2.0.exe` (cùng thư mục với `Install-Driver.ps1`)

Chạy `RemoteView-Setup-1.2.0.exe` bằng quyền Administrator. Host và Android Client cùng phiên bản 1.2.0. Để dùng NVENC, cài FFmpeg có encoder `h264_nvenc` và thêm `ffmpeg.exe` vào `PATH`; Host không đóng gói FFmpeg và tự chuyển sang JPEG nếu NVENC không khả dụng. Virtual Display Driver chỉ được tải, xác minh chữ ký/checksum và cài bằng nefcon khi client đầu tiên kết nối; không cần bật test signing hoặc tắt Secure Boot.

Cài `RemoteView.apk` trên Android bằng Android Studio hoặc `adb install -r RemoteView.apk`. Mở app, chạm host trong danh sách để kết nối. Nếu router chặn multicast/broadcast, nhập IP Windows host trong ô fallback rồi bấm `Kết nối IP host`.

## Phiên bản
Yêu cầu nâng phiên bản nhỏ mỗi lần chỉnh sửa (ví dụ 1.1.1 lên 1.1.2)

v1.2.0 tối ưu capture DXGI và cấu hình NVENC độ trễ thấp để xử lý vấn đề FPS/độ trễ.

## Luồng

1. `RemoteView-Setup-1.2.0.exe` cài WindowsHost mà không khởi động Virtual Display Driver.
2. WindowsHost quảng bá host bằng multicast UDP 5001 và chờ client.
3. Android tự tìm host và hiển thị tên/IP.
4. Android tự đọc độ phân giải vật lý/tần số quét rồi chạm host.
5. Android gửi `RVCONFIG` với mã yêu cầu tới UDP 5002 và chờ Host xác nhận trước khi mở luồng video; các lần thử lại không áp dụng cấu hình lặp lại.
6. WindowsHost cài driver nếu cần, bật monitor theo cấu hình Android và stream qua TCP 5003.
7. Android gửi heartbeat mỗi 2 giây; nếu Host không nhận heartbeat trong 8 giây, Host xem client đã offline và đóng virtual display nếu không còn client nào. Ngắt kết nối bình thường cũng đóng màn ảo. Android bỏ frame cũ khi giải mã chậm; thanh chất lượng chỉ đổi mức nén, không đảm bảo tăng FPS; giới hạn mạng 5 Mbps, 15 Mbps hoặc không giới hạn.

Windows Host và Android Client hiện phát hành phiên bản `1.2.0`. Host hiển thị địa chỉ IPv4, cho phép bật/tắt khởi động cùng Windows và ghi lịch sử kết nối/ngắt kết nối tại `%ProgramData%\RemoteView\host.log`; chỉ cho phép một Host chạy mỗi máy. Đóng cửa sổ Host cho phép thu xuống khay hoặc thoát hoàn toàn, có tùy chọn ghi nhớ. Giao diện Host và Client dùng nền sáng, màu nhấn teal `#18E0D9` và overlay `#8718E0D9`. Lỗi cài driver được ghi tại `%ProgramData%\RemoteView\driver-install-details.log`; Code 43 được khôi phục bằng cách tạo lại device node và đưa cấu hình về 1920x1080@60, nhưng monitor chỉ bật sau khi client kết nối.

Trong khi stream, Host ghi thống kê DXGI/NVENC trực tiếp hoặc capture+scale, pipeline H.264/NVENC hay JPEG và gửi TCP mỗi 5 giây vào `%ProgramData%\RemoteView\host.log`. Android ghi thời gian nhận/giải mã và frame bị thay thế mỗi 5 giây vào thư mục `Downloads` với tên `RemoteView-stream-*.log`; đồng thời giữ bản trong thư mục riêng của ứng dụng. Host ưu tiên DXGI Desktop Duplication trực tiếp sang NVENC; encoder đặt tune ultra-low-latency, delay/lookahead bằng 0 và một surface để hạn chế frame chờ. Fallback GDI/NVENC vẫn được giữ lại.

Android giải mã H.264 trực tiếp ra TextureView bằng MediaCodec; luồng JPEG fallback được giải mã về RGB_565.

Virtual Display Driver luôn ở trạng thái tắt khi Windows khởi động hoặc khi không có Android kết nối. Host chỉ bật driver sau khi nhận `RVCONFIG`, rồi tắt lại khi Android ngắt kết nối hoặc đóng ứng dụng.

Trong giao diện Windows Host có tùy chọn `Khởi động cùng Windows`. Khi bật, RemoteView chạy ẩn ở tray sau khi Windows khởi động; lần khởi chạy này và các instance trùng lặp không bật cửa sổ cảnh báo.

## Build lại

Windows installer:

```powershell
cd Installer
.\Build-Installer.ps1
```

Android APK:

```powershell
cd AndroidClient
gradle clean assembleDebug
```

## Discovery

Discovery dùng UDP multicast `239.255.255.250:5001`, broadcast `255.255.255.255:5001` và probe trực tiếp toàn bộ subnet Wi‑Fi tới UDP 5002. Cấu hình được gửi bằng UDP 5002.

Android cần cùng Wi-Fi/LAN với Windows. Nếu router tách client hoặc chặn multicast, host sẽ không hiện trong danh sách.
