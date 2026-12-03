@echo off
:: uniripper.cmd - Universal entry point for UniRipper suite
:: Routes through the canonical job/config boundary, then the compatibility engine
set "SCRIPT_DIR=%~dp0"
powershell -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT_DIR%UniRipper.ps1" %*
exit /b %errorlevel%
