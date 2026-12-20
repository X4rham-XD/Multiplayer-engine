@echo off
rem Windows launcher for the Multi Engine CLI: multiengine detect|scan|scaffold ...
rem Needs Python 3.10+ (python.org or Microsoft Store). Scaffold also needs: py -3 -m pip install -r tools\requirements.txt
set "PYTHONPATH=%~dp0tools;%PYTHONPATH%"
where py >nul 2>nul && (py -3 -m multiengine %*) || (python -m multiengine %*)
