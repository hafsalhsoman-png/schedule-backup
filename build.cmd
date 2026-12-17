@echo off
cd /d "%~dp0"
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /optimize+ /win32icon:app.ico /out:ScheduleBackup.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Xml.dll /r:System.Core.dll ScheduleBackup.cs
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /optimize+ /win32icon:app.ico /out:ScheduleBackupSetup.exe /resource:ScheduleBackup.exe,ScheduleBackup.exe /r:System.Windows.Forms.dll /r:System.Core.dll /r:System.Xml.dll /r:System.Xml.Linq.dll Setup.cs
