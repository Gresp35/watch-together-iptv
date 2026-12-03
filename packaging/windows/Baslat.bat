@echo off
rem Steam Watch Together - IPTV
rem Steam acik ve giris yapilmis olmali (Spacewar / AppID 480 kullanilir).
cd /d "%~dp0"
start "" "%~dp0SteamWatchTogether\SteamWatchTogether.exe" %*
