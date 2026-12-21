@echo off
setlocal
pushd "%~dp0.." || exit /b 1
dotnet run --project scripts\Demo -c Release -- %*
set "result=%errorlevel%"
popd
exit /b %result%
