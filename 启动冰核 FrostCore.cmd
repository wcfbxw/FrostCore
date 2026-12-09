@echo off
if exist "%~dp0FrostCore.exe" (
    start "" "%~dp0FrostCore.exe"
) else (
    start "" "%~dp0publish\FrostCore.exe"
)
