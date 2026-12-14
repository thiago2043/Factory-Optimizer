@echo off
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0abrir_app.ps1"
if errorlevel 1 pause
