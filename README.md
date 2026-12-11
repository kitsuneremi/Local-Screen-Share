# RemoteView

RemoteView tạo một virtual display Windows trên mạng LAN. Host Windows cấu hình Virtual Display Driver của VirtualDrivers (MikeTheTech); Android tự đọc độ phân giải vật lý/tần số quét của màn hình, tìm host và chạm host để cấu hình monitor theo đúng thông số Android.

## Thành phần

- `VirtualDriver`: script cài/gỡ/restart Virtual Display Driver đã được Microsoft ký.
- `WindowsHost`: C# WinForms ghi cấu hình Virtual Display Driver, chụp virtual display và stream JPEG tới Android.
- `AndroidClient`: Kotlin app tìm host bằng multicast/broadcast, tự đọc physical resolution/fps, gửi cấu hình và hiển thị stream.
- `Installer`: Inno Setup package, cài WindowsHost và virtual display driver.

## File đã build

- Windows installer: `dist\Installer\RemoteView-Setup.exe`
- Android APK: `dist\AndroidClient\RemoteView.apk`
- Windows standalone: `dist\WindowsHost\RemoteView.Host.exe`

Chạy `RemoteView-Setup.exe` bằng quyền Administrator. Installer tải gói driver-only đã ký từ release chính thức của VirtualDrivers, xác minh checksum/chữ ký và tạo device bằng nefcon; không cần bật test signing hoặc tắt Secure Boot.

Cài `RemoteView.apk` trên Android bằng Android Studio hoặc `adb install -r RemoteView.apk`. Mở app, chạm host trong danh sách để kết nối. Nếu router chặn multicast/broadcast, nhập IP Windows host trong ô fallback rồi bấm `Kết nối IP host`.

## Luồng

1. `RemoteView-Setup.exe` cài driver và WindowsHost.
2. WindowsHost ghi `C:\VirtualDisplayDriver\vdd_settings.xml` và restart Virtual Display Driver.
3. WindowsHost quảng bá host bằng multicast UDP 5001.
4. Android tự tìm host và hiển thị tên/IP.
5. Android tự đọc độ phân giải vật lý/tần số quét rồi chạm host.
6. Android gửi `RVCONFIG` tới UDP 5002.
7. WindowsHost cập nhật `vdd_settings.xml`, bật Virtual Display Driver và Windows thấy monitor mới.
8. Android mở TCP 5003 tới WindowsHost; Host chụp virtual display và gửi JPEG frame để Android hiển thị toàn màn hình, với menu overlay có thể thu gọn.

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
