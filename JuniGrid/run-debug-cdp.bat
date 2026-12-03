@echo off
rem 双击就能带调试端口启动（双击 run-debug.bat 传不了参数，所以留这个壳）。
rem 起来之后窗口留着别关，Agent 会连 127.0.0.1:9333 读界面做真机验证。
call "%~dp0run-debug.bat" cdp
