@echo off
setlocal
rem iPhone Control installer.
rem  1. checks Python, 2. creates touch\venv with the pinned packages,
rem  3. builds app\IPhoneControl.exe with Windows' own C# compiler,
rem  4. adds "iPhone Control" shortcuts to the Desktop and Start menu.
rem Nothing starts with Windows, no admin rights needed. Run it again after moving the folder.

set "ROOT=%~dp0"
if "%ROOT:~-1%"=="\" set "ROOT=%ROOT:~0,-1%"
set "VENV=%ROOT%\touch\venv"

where python >nul 2>nul || (
  echo Python was not found. Install Python 3.11 or newer from https://www.python.org/downloads/
  echo ^(tick "Add python.exe to PATH" during setup^), then run install.bat again.
  pause & exit /b 1
)
python -c "import sys; sys.exit(sys.version_info < (3, 11))" >nul 2>nul || (
  echo Python 3.11 or newer is needed. Get it from https://www.python.org/downloads/
  pause & exit /b 1
)

if not exist "%VENV%\Scripts\python.exe" (
  echo [1/3] Creating the Python environment...
  python -m venv "%VENV%" || (pause & exit /b 1)
)
echo [1/3] Installing packages ^(a few minutes the first time^)...
"%VENV%\Scripts\python.exe" -m pip install -q --disable-pip-version-check -r "%ROOT%\touch\requirements.txt" || (
  echo Package install failed. Check your internet connection and run install.bat again.
  pause & exit /b 1
)

echo [2/3] Building the app...
powershell -NoProfile -ExecutionPolicy Bypass -File "%ROOT%\app\build.ps1" || (pause & exit /b 1)

echo [3/3] Creating shortcuts...
powershell -NoProfile -ExecutionPolicy Bypass -Command ^
  "$ws = New-Object -ComObject WScript.Shell;" ^
  "foreach ($dir in @([Environment]::GetFolderPath('Desktop'), (Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs'))) {" ^
  "  $s = $ws.CreateShortcut((Join-Path $dir 'iPhone Control.lnk'));" ^
  "  $s.TargetPath = Join-Path $env:ROOT 'app\IPhoneControl.exe';" ^
  "  $s.WorkingDirectory = Join-Path $env:ROOT 'app';" ^
  "  $s.Description = 'Use your iPhone from Windows';" ^
  "  $s.Save() }" || echo Could not create shortcuts. Start app\IPhoneControl.exe directly.

echo.
echo Done. First time only: plug in your iPhone and run phone-setup.bat.
echo After that, open "iPhone Control" from the Desktop or Start menu.
pause
