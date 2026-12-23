@echo off
rem Builds the program into bin\ and runs the tests. Needs only Windows (.NET Framework 4).
cd /d "%~dp0"
if not exist bin mkdir bin
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /codepage:65001 /r:System.Net.Http.dll /r:System.Web.Extensions.dll /r:System.Security.dll
%CSC% /target:winexe /out:bin\FollowUserPhoenix.exe FollowUserPhoenix.cs || exit /b 1
%CSC% /main:Test /out:bin\FollowUserPhoenix.Test.exe FollowUserPhoenix.cs FollowUserPhoenix.Test.cs || exit /b 1
bin\FollowUserPhoenix.Test.exe
