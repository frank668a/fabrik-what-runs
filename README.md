# Fabrik's What Runs

Fabrik's What Runs is an open-source utility for Windows 11 x64. Use it to find the process that is using a file, see which local files a process has open, and close the application when you need to release a file.

## Use What Runs

1. Launch `WhatRuns.exe`. In **Processes**, filter by name, PID, or executable path. Select a process and choose **View Open Files**.
2. In **Find File Users**, enter or browse for a local file. You can also drop one file onto the window or double-click a path in **Processes**. Select a result and choose **View Process** to go back to the process list.
3. Choose **Check Sharing Conflict** to check whether file sharing blocks the access Windows uses for a rename. If there is a conflict, **Notify Me When Available** checks that path every two seconds for up to two minutes. The check leaves the file intact.
4. Use **Close Application** to request a normal close. **Force Stop** terminates the selected process after confirmation. Save your work first.

Closing the window keeps What Runs in the Windows notification area. The process list stops polling while the window is hidden. A file notification you requested can still run. Use **Exit** in the notification area to close What Runs completely.

## Build from source

Install the .NET 10 SDK on Windows. No third-party packages are required.

```powershell
dotnet build WhatRuns.csproj
dotnet run --project WhatRuns.csproj
dotnet publish WhatRuns.csproj -c Release -r win-x64 -p:PublishProfile=WindowsX64
```

The publish command produces `artifacts/win-x64/WhatRuns.exe`. It includes the .NET runtime and runs on Windows 11 x64 without a separate runtime installation.

The source repository is [frank668a/fabrik-what-runs](https://github.com/frank668a/fabrik-what-runs). The source is available under the [MIT License](LICENSE).

## What the results mean

- Searches accept individual files on local drives. Visibility depends on Windows permissions. The process scan can return partial results if Windows restricts a handle or the scan reaches its time limit.
- Windows Restart Manager reports processes and services that use a file. A process can have a file open and still allow other programs to rename it. The sharing test describes the current open attempt. Permissions, a new conflict, or conditions at the destination can still affect a later rename.
- Process commands are limited to eligible processes in your current session. Services and critical processes are excluded. Windows can deny access to other applications.
- The application uses the current account and keeps all inspection results on the device. System-provided controls, such as the file picker, may follow the Windows display language.
