@echo off
rem Indirici'yi derler ve Program klasorune koyar (tarayici eklentisi oradaki Indirici.Host.exe'yi kullanir).
rem Gerekli: .NET 10 SDK  ->  https://dotnet.microsoft.com/download
cd /d "%~dp0"

tasklist /fi "imagename eq Indirici.exe" 2>nul | find /i "Indirici.exe" >nul
if not errorlevel 1 (
  echo Indirici su an acik. Once programi kapatin, sonra bu dosyayi tekrar calistirin.
  pause
  exit /b 1
)

dotnet --version >nul 2>nul
if errorlevel 1 (
  echo .NET SDK bulunamadi. https://dotnet.microsoft.com/download adresinden .NET 10 SDK kurun.
  pause
  exit /b 1
)

dotnet publish src\Indirici.App\Indirici.App.csproj -c Release -o Program
if errorlevel 1 (
  echo.
  echo DERLEME BASARISIZ. Yukaridaki hata mesajlarina bakin.
  pause
  exit /b 1
)

echo.
echo Hazir: Program\Indirici.exe
pause
