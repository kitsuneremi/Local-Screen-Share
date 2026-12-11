# RemoteView virtual display

RemoteView dùng Virtual Display Driver của VirtualDrivers (MikeTheTech), package đã được Microsoft ký. Driver này cài được khi Secure Boot bật và không cần test signing.

## Cài

Chạy PowerShell với quyền Administrator:

```powershell
Set-ExecutionPolicy -Scope Process Bypass
.\Install.ps1
```

Script tải gói `VirtualDisplayDriver-x64.Driver.Only.zip` từ release chính thức, xác minh SHA-256/chữ ký, dùng nefcon để tạo `Root\MttVDD`, đặt `VDDPATH` và cấp quyền ghi cấu hình cho RemoteView.

## Cấu hình

WindowsHost ghi `C:\VirtualDisplayDriver\vdd_settings.xml` với một monitor, resolution và refresh rate từ Android. Sau đó Host chạy `Restart-Driver.ps1` để restart `ROOT\MttVDD`.

Không còn đóng gói hoặc cài `IddSampleDriver` tự ký. Các file Microsoft sample trong thư mục này chỉ là tài nguyên phát triển cũ, không được installer sử dụng.
