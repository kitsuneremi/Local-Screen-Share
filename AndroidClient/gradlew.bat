@echo off
where gradle >nul 2>nul
if %errorlevel% neq 0 (
    echo Gradle is required. Install Gradle 8.10.2 or use Android Studio.
    exit /b 1
)
gradle -p "%~dp0" %*
