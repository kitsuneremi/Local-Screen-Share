# RemoteView

RemoteView tạo một virtual display Windows trên mạng LAN. Host Windows cấu hình Virtual Display Driver của VirtualDrivers (MikeTheTech); Android tự đọc độ phân giải vật lý/tần số quét của màn hình, tìm host và chạm host để cấu hình monitor theo đúng thông số Android.

## Thành phần

- `VirtualDriver`: script cài/gỡ/restart Virtual Display Driver đã được Microsoft ký.
- `WindowsHost`: C# WinForms ghi cấu hình Virtual Display Driver, chụp virtual display và stream JPEG tới Android.
- `AndroidClient`: Kotlin app tìm host bằng multicast/broadcast, tự đọc physical resolution/fps, gửi cấu hình và hiển thị stream.
- `Installer`: Inno Setup package cài WindowsHost; virtual display chỉ được kích hoạt theo yêu cầu kết nối.

## File đã build

- Windows installer: `dist\Installer\RemoteView-Setup-1.1.0.exe`
- Android APK: `dist\AndroidClient\RemoteView.apk`
- Windows standalone: `dist\WindowsHost\RemoteView.Host-1.1.0.exe` (cùng thư mục với `Install-Driver.ps1`)

Chạy `RemoteView-Setup-1.1.0.exe` bằng quyền Administrator. Virtual Display Driver chỉ được tải, xác minh chữ ký/checksum và cài bằng nefcon khi client đầu tiên kết nối; không cần bật test signing hoặc tắt Secure Boot.

Cài `RemoteView.apk` trên Android bằng Android Studio hoặc `adb install -r RemoteView.apk`. Mở app, chạm host trong danh sách để kết nối. Nếu router chặn multicast/broadcast, nhập IP Windows host trong ô fallback rồi bấm `Kết nối IP host`.

## Luồng

1. `RemoteView-Setup-1.1.0.exe` cài WindowsHost mà không khởi động Virtual Display Driver.
2. WindowsHost quảng bá host bằng multicast UDP 5001 và chờ client.
3. Android tự tìm host và hiển thị tên/IP.
4. Android tự đọc độ phân giải vật lý/tần số quét rồi chạm host.
5. Android gửi `RVCONFIG` tới UDP 5002.
6. WindowsHost cài driver nếu cần, bật monitor theo cấu hình Android và stream qua TCP 5003.
7. Khi client ngắt kết nối, WindowsHost đặt số virtual display về 0. Android bỏ frame cũ khi giải mã chậm; có slider hiệu năng/chất lượng và giới hạn mạng 5 Mbps, 15 Mbps hoặc không giới hạn.

Host và Android hiện phát hành cùng phiên bản `1.1.0`. Host hiển thị địa chỉ IPv4, cho phép bật/tắt khởi động cùng Windows và ghi lịch sử kết nối/ngắt kết nối tại `%ProgramData%\RemoteView\host.log`; chỉ cho phép một Host chạy mỗi máy. Đóng cửa sổ Host cho phép thu xuống khay hoặc thoát hoàn toàn, có tùy chọn ghi nhớ. Giao diện Host và Client dùng nền sáng, màu nhấn teal `#18E0D9` và overlay `#8718E0D9`. Lỗi cài driver được ghi tại `%ProgramData%\RemoteView\driver-install-details.log`; Code 43 được khôi phục bằng cách tạo lại device node và đưa cấu hình về 1920x1080@60, nhưng monitor chỉ bật sau khi client kết nối.

Virtual Display Driver luôn ở trạng thái tắt khi Windows khởi động hoặc khi không có Android kết nối. Host chỉ bật driver sau khi nhận `RVCONFIG`, rồi tắt lại khi Android ngắt kết nối hoặc đóng ứng dụng.

Trong giao diện Windows Host có tùy chọn `Khởi động cùng Windows`. Khi bật, RemoteView chạy ngầm ở tray sau khi Windows khởi động.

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
