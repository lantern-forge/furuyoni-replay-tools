@echo off
title Furuyoni Replay Capture - Uninstall
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0files\install.ps1" -Uninstall %*
