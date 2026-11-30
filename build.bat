@echo off

dotnet fsi --exec "%~dp0\build.fsx" -- %*

:ok
exit /b 0

:error
setlocal _errorlevel=%errorlevel%
echo Build failed.
exit /b %_errorlevel%
