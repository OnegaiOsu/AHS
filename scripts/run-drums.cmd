@echo off
rem Runs run-drums.ps1 for this one call, without changing the machine's PowerShell script policy.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0run-drums.ps1" %*
