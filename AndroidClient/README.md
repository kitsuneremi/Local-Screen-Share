# RemoteView Android Client

Ứng dụng Kotlin tìm Windows host bằng UDP multicast/broadcast và probe subnet Wi‑Fi, tự đọc độ phân giải vật lý/tần số quét, gửi cấu hình tới host và hiển thị stream TCP.

## Build

Mở thư mục bằng Android Studio hoặc chạy Gradle 8.13:

```powershell
gradle -p . assembleDebug
```

## Chạy

1. Cài APK.
2. App tự hiển thị độ phân giải vật lý, tần số quét và density.
3. Chạm host trong danh sách. Nếu không thấy host, nhập IP Windows host và bấm `Kết nối IP host`.
4. WindowsHost tạo hoặc cập nhật virtual display theo đúng thông số màn hình Android.
5. App chuyển sang chiều ngang, tự kết nối TCP 5003 và hiển thị hình ảnh virtual display toàn màn hình.
6. Bấm icon menu nhỏ để mở/đóng bảng chọn bên cạnh; thanh `Độ mờ menu` điều chỉnh độ trong suốt để menu ít che hình.
7. Trong menu, slider `Chất lượng hình ảnh` đổi QP/chất lượng nén H.264/JPEG; nó không làm giảm độ phân giải và không đảm bảo tăng FPS. Giới hạn mạng chọn 5 Mbps, 15 Mbps hoặc không giới hạn. Stream nhắm mục tiêu 60 FPS.

Client version: `1.2.0` (tương thích Host 1.1.2+). Yêu cầu tạo màn hình ảo được gửi kèm mã yêu cầu, Host phải xác nhận trước khi Client mở luồng video. Decoder H.264 xả output khi hết input buffer và bỏ frame trễ thay vì làm ngắt kết nối. Giao diện dùng màu nhấn teal `#18E0D9`, overlay `#8718E0D9` và nền sáng đồng bộ với Host.
