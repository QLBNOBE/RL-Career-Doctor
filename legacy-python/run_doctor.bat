@echo off
title RL Career Doctor
set "SCRIPT_DIR=%~dp0"

if exist "%LOCALAPPDATA%\RLBotGUIX\Python311\pythonw.exe" (
    start "" "%LOCALAPPDATA%\RLBotGUIX\Python311\pythonw.exe" "%SCRIPT_DIR%app.py"
    exit /b 0
)

where pythonw >nul 2>&1
if %errorlevel%==0 (
    start "" pythonw "%SCRIPT_DIR%app.py"
    exit /b 0
)

where python >nul 2>&1
if %errorlevel%==0 (
    python "%SCRIPT_DIR%app.py"
    exit /b 0
)

echo Python 3 with tkinter was not found. Please install Python 3 from python.org.
pause
