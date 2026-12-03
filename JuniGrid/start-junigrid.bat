@echo off
rem Launch the installed JuniGrid (E:\JuniGrid1). Agent-launched GUI processes get reaped
rem by the sandbox job object, so this one-click file is how to start it by hand.
set "EXE=E:\JuniGrid1\JuniGrid.exe"
if not exist "%EXE%" (
    echo [x] not found: %EXE%
    pause
    exit /b 1
)
start "" /d "E:\JuniGrid1" "%EXE%"
exit /b 0
