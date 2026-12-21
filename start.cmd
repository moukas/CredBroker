@echo off
setlocal
call "%~dp0scripts\start.cmd" %*
exit /b %errorlevel%
