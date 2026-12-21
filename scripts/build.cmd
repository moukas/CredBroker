@echo off
setlocal
pushd "%~dp0.." || exit /b 1
dotnet build CredentialBroker.sln -c Release %*
set "result=%errorlevel%"
popd
exit /b %result%
