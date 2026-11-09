@echo off
setlocal
rem One-time iPhone setup: checks the USB connection, shows the Developer Mode switch,
rem and mounts Apple's developer image. Plug the iPhone in with a cable and unlock it first.
set "PY=%~dp0touch\venv\Scripts\python.exe"
if not exist "%PY%" ( echo Run install.bat first. & pause & exit /b 1 )

echo Step 1: looking for your iPhone over USB...
"%PY%" -c "import asyncio, sys; from pymobiledevice3.usbmux import list_devices; sys.exit(0 if any(d.is_usb for d in asyncio.run(list_devices())) else 1)" 2>nul || (
  echo.
  echo No iPhone found. Check that:
  echo   - the "Apple Devices" app ^(Microsoft Store^) or iTunes is installed - it brings the USB driver
  echo   - the iPhone is plugged in, unlocked, and you tapped "Trust" on it
  pause & exit /b 1
)
echo   Found it.

echo.
echo Step 2: Developer Mode
"%PY%" -m pymobiledevice3 amfi developer-mode-status 2>nul | findstr /i "true" >nul && (
  echo   Already on.
  goto mount
)
"%PY%" -m pymobiledevice3 amfi reveal-developer-mode
echo   On the iPhone: Settings ^> Privacy ^& Security ^> Developer Mode ^> On.
echo   The phone restarts. After it is back, unlock it, tap "Turn On", enter your passcode.
echo   Then run phone-setup.bat again.
pause & exit /b 0

:mount
echo.
echo Step 3: mounting Apple's developer image ^(downloads it the first time^)...
"%PY%" -m pymobiledevice3 mounter auto-mount || (
  echo Could not mount it. Unlock the iPhone and run phone-setup.bat again.
  pause & exit /b 1
)
echo.
echo All set. Open "iPhone Control". After the first USB connection it also works over Wi-Fi.
pause
