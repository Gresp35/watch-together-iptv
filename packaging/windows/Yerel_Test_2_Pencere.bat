@echo off
rem Ayni bilgisayarda iki pencere acar ve LAN modunda birbirine baglar (Steam gerekmez).
rem Senkronizasyonu kendi basina denemek icin: bir pencerede yayin ac, digerinde durdur/sar.
cd /d "%~dp0"
start "" "%~dp0SteamWatchTogether\SteamWatchTogether.exe" --no-steam --name Pencere1 --lan-host 27515
timeout /t 3 /nobreak >nul
start "" "%~dp0SteamWatchTogether\SteamWatchTogether.exe" --no-steam --name Pencere2 --lan-join 127.0.0.1:27515
