@echo off
echo ================================================================
echo  Building RL Career Doctor v2.0-beta (Lightweight + Standalone)
echo ================================================================

echo [1/2] Building lightweight EXE (requires .NET 8 Desktop Runtime)...
dotnet publish RLCareerDoctor\RLCareerDoctor.csproj ^
    -c Release ^
    -r win-x64 ^
    --self-contained false ^
    -p:PublishSingleFile=true ^
    -p:IncludeNativeLibrariesForSelfExtract=true ^
    -o dist_v2

if errorlevel 1 (
    echo Lightweight build failed!
    pause
    exit /b 1
)

echo.
echo [2/2] Building standalone Self-Contained EXE (no .NET install required)...
dotnet publish RLCareerDoctor\RLCareerDoctor.csproj ^
    -c Release ^
    -r win-x64 ^
    --self-contained true ^
    -p:PublishSingleFile=true ^
    -p:IncludeNativeLibrariesForSelfExtract=true ^
    -p:EnableCompressionInSingleFile=true ^
    -o dist_v2\standalone

if errorlevel 1 (
    echo Standalone build failed!
    pause
    exit /b 1
)

copy /Y dist_v2\standalone\RLCareerDoctor.exe dist_v2\RLCareerDoctor_Standalone.exe >nul

echo.
echo Both builds succeeded!
echo  - Lightweight (~370 KB): dist_v2\RLCareerDoctor.exe
echo  - Standalone  (no .NET): dist_v2\RLCareerDoctor_Standalone.exe
pause
