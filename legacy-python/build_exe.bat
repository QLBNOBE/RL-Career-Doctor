@echo off
title Build RL Career Doctor EXE
cd /d "%~dp0"

echo Checking PyInstaller...
python -m PyInstaller --version >nul 2>&1
if errorlevel 1 (
    echo Installing PyInstaller...
    python -m pip install pyinstaller
)

echo Building standalone RLCareerDoctor.exe...
python -m PyInstaller --noconfirm --onefile --windowed --name "RLCareerDoctor" app.py

echo.
if exist "dist\RLCareerDoctor.exe" (
    echo SUCCESS! Output built at: dist\RLCareerDoctor.exe
) else (
    echo Build failed. Check output above.
)
pause
