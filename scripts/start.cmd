@echo off
setlocal
pushd "%~dp0.." || exit /b 1
set "check="
if /i "%~1"=="--check" set "check=-Check"
call scripts\build.cmd --nologo -v:q
if errorlevel 1 goto failed
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -STA -File ".\scripts\packaging\runtime\tray.ps1" -Root "." -FromSource %check%
if errorlevel 1 goto failed
popd
exit /b 0
:failed
popd
echo Could not start Credential Broker. Check the errors above.
if not defined check pause
exit /b 1
