@echo off
setlocal EnableExtensions DisableDelayedExpansion
set "result=1"
set "script=build\scripts\MCM - Build.py"
set "check=import sys; sys.exit(sys.version_info < (3, 9))"

pushd "%~dp0" || goto :finish
if not exist "%script%" (
    >&2 echo ERROR: Extract the complete MCM source ZIP, including the build folder.
    goto :done
)

set "pythonCmd=py -3"
%pythonCmd% -c "%check%" >nul 2>&1 && goto :build
set "pythonCmd=python"
%pythonCmd% -c "%check%" >nul 2>&1 && goto :build
>&2 echo ERROR: Install Python 3.9 or newer and enable the Python launcher or add Python to PATH.
goto :done

:build
%pythonCmd% -B "%script%" %*
set "result=%errorlevel%"

:done
popd
:finish
if not "%result%"=="0" echo Build failed ^(exit code %result%^).
if not defined CI if not defined MCM_NO_PAUSE pause
exit /b %result%
