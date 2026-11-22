@echo off
cd /d "%~dp0"
if exist "ApexCoachNative\bin\Release\net9.0-windows\HopeDiff.exe" (
    start "" "ApexCoachNative\bin\Release\net9.0-windows\HopeDiff.exe"
) else if exist "HopeDiff.exe" (
    start "" "HopeDiff.exe"
) else if exist "ApexCoachNative\bin\Release\net9.0-windows\ApexCoach.exe" (
    start "" "ApexCoachNative\bin\Release\net9.0-windows\ApexCoach.exe"
) else (
    where pythonw >nul 2>nul
    if %ERRORLEVEL%==0 (
        start "" pythonw overlay_app.py
    ) else (
        start "" python overlay_app.py
    )
)
