@echo off
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0abrir_app.ps1" -Editor
if errorlevel 1 pause
