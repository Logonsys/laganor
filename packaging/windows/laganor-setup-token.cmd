@echo off
setlocal
fltmc >nul 2>&1
if errorlevel 1 (
  if /i "%~1"=="elevated" (
    echo Laganor setup token needs administrator rights.
    pause
    exit /b 1
  )
  powershell.exe -NoProfile -NonInteractive -Command "try { Start-Process -Verb RunAs -FilePath '%~f0' -ArgumentList 'elevated' -ErrorAction Stop } catch { exit 1 }"
  if errorlevel 1 (
    echo Windows did not give administrator rights, so the token cannot be read.
    pause
  )
  exit /b
)
"%~dp0laganor.exe" local setup-token
if errorlevel 1 goto done
set "CONSOLE="
if defined LAGANOR_HOME (set "ADDRESS=%LAGANOR_HOME%\console.url") else (set "ADDRESS=%ProgramData%\Laganor\console.url")
if exist "%ADDRESS%" for /f "usebackq tokens=1,* delims==" %%a in ("%ADDRESS%") do if /i "%%a"=="URL" set "CONSOLE=%%b"
echo.
if defined CONSOLE (
  echo Enter this token on the first page of the Laganor console: %CONSOLE%
) else (
  echo Enter this token on the first page of the Laganor console: Start menu, Laganor, Laganor console.
)
:done
echo.
pause
