@echo off
call "%~dp0update-core.bat" -RestoreLatest %*
exit /b %ERRORLEVEL%
