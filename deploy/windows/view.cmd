@echo off
rem Opens the dashboards of your servers in the browser. Double-click it on your PC, and keep its window open.
"%~dp0guardkeep.exe" --view
if errorlevel 1 pause
