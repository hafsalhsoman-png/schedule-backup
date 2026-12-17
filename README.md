# Schedule Backup

A small Windows app that backs up folders on a schedule, to another drive or to a shared folder on another PC.

## Install

Download `ScheduleBackupSetup.exe` from the Releases page and run it. No administrator rights are needed.

The file is not code-signed, so Windows may show "Windows protected your PC". Choose **More info**, then **Run anyway**, if you downloaded it from this page.

## Features

- Folder to folder and PC to PC (network share) backup
- Daily, weekly or every few hours, using Windows Task Scheduler
- Copy modes: new and changed files, exact mirror, dated folders, mirror with deleted files kept separately
- Progress percentage in the app and in a tray icon
- Log for each job

## Limits

- Scheduled backups run only while you are signed in to Windows.
- Files locked by other programs are skipped and reported.

## Build from source

Run `build.cmd`. It uses the C# compiler that comes with the .NET Framework 4 in Windows.
