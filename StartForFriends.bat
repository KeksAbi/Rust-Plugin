@echo off
rem Starts the server when it is off and opens it for friends. Close it again: tools\GoPublic.ps1 -Off
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0tools\GoPublic.ps1" -Start
pause
