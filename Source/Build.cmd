@echo off
setlocal
set "LIBDIR=%ProgramFiles%\SOLIDWORKS Corp\SOLIDWORKS\api\redist"
if not "%~1"=="" set "LIBDIR=%~1"
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
"%CSC%" /nologo /optimize+ /platform:x64 /target:winexe /codepage:65001 "/link:%LIBDIR%\SolidWorks.Interop.sldworks.dll" "/link:%LIBDIR%\SolidWorks.Interop.swconst.dll" "/out:%~dp0..\SWMerge.exe" "%~dp0Merge.cs"
exit /b %errorlevel%
