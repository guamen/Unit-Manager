# Unit Manager

Unit Manager is a Windows desktop application by Guaroa Software Corporation for finding files and folders, inspecting running processes, and diagnosing resource usage. It is built with C# and Windows Forms.

## Download for Windows

- [Windows x64 installer (Setup.exe)](https://raw.githubusercontent.com/guamen/Unit-Manager/main/Build/Unit-Manager-1.1.2-win-x64-Setup.exe)
- [Windows x64 portable package (ZIP)](https://raw.githubusercontent.com/guamen/Unit-Manager/main/Build/Unit-Manager-1.1.2-win-x64.zip)

Setup requires administrator permission and installs Unit Manager for all users. If the **.NET 10 Desktop Runtime (x64)** is missing, Setup downloads it from Microsoft, installs it, and continues with Unit Manager. This download requires an internet connection.

For the portable package, extract the ZIP and open `Unit Manager.exe`. If the required runtime is missing, the Windows .NET launcher offers a Microsoft download. Install the runtime and reopen `Unit Manager.exe`.

Choose **About → Check for updates** to compare your version with the latest published build. For an installed copy, close Unit Manager and run the newer Setup to upgrade. For a portable copy, extract the new ZIP to a new folder.

## Requirements

- Windows
- .NET 10 SDK to build from source
- .NET 10 Desktop Runtime to run the framework-dependent executable
- Administrator permissions for per-process disk and network measurements in PC Diagnostics

## Build and run

From the repository root in PowerShell, run:

```powershell
dotnet build FileViewer.sln -c Release
& ".\bin\Release\net10.0-windows\Unit Manager.exe"
```

To launch directly into **PC Diagnostics**, use:

```powershell
dotnet run --project FileViewer.csproj -- --diagnostic
```

## Features

- **File Search** finds files and folders on a selected drive. Filter by name or wildcard, extension, creation date, or file size. The junk-file filter identifies categories such as crash dumps, logs, and temporary files. Folder sizes include files the scan could access in nested folders. You can open a result's location or permanently delete it after confirming.
- **File Copy** copies files and folders between local paths, Windows shares, and FTP, explicit FTPS, or SFTP servers. Use **Add Files**, **Add Folders**, or **Add Path**. You can also right-click a File Search result and choose **Add to File Copy**.
- **Uninstaller** queues Windows desktop programs and Microsoft Store apps for the current account, then lets you review application-owned files, logs, registry entries, and shortcuts left behind.
- **Task Manager** shows running processes and refreshes every three seconds by default. Inspect CPU and memory usage, threads, modules, network connections, and hosted services. You can also change process priority or CPU affinity, suspend or resume a process, end it, or create a memory dump.
- **PC Diagnostics** samples CPU, RAM, disk reads and writes, and incoming and outgoing traffic. Select a column header to sort, or filter the table to processes that host services. Each row reports usage for the entire process. Internet usage is estimated from traffic involving public IP addresses. The app may recommend lowering an application's CPU priority or requesting that it close. Applying either action requires confirmation.

Choose **Run as administrator** in **PC Diagnostics** for disk and network measurements. Unit Manager closes the previous instance after Windows starts the elevated one.

**Network Monitor** automatically saves a CSV for each monitoring session. The filename includes the local start time down to milliseconds. The CSV receives each displayed sample, normally every five seconds, until you choose **Stop Monitoring**. Use **Open Logs** to find the saved files.

## File Copy and 7-Zip

Use an absolute local or UNC path, or enter a remote URL such as `sftp://user@server/backup` or `ftps://server/backups`. Enter credentials separately using the connection dialog. SFTP uses the server's expected SHA256 host key fingerprint and supports passwords or private keys. Credentials are kept in memory for the current app session.

Use **Pause** and **Resume** to continue the saved job, including after closing the app. Completed items are skipped, and transfers continue from the size of the partial destination file. If an FTP server rejects resume commands, the current file starts over. Existing destination files are left in place. File Copy reports links and special files it skips during recursive copies.

To package the listed sources together, install [7-Zip](https://www.7-zip.org/) and select **Package with 7-Zip before copying**. Set a volume size in MiB for a split archive, or leave it at 0 for one `.7z` file. Choose a local destination to save the archive on your computer, or a remote destination to transfer it. The working folder holds the archive and any downloaded sources until the job completes. When resuming, Unit Manager reuses a finished archive or restarts interrupted compression. Keep the numbered parts together and open `.7z.001` to extract them.

## Uninstall programs

In **Uninstaller**, use Ctrl or Shift to select several rows and choose **Uninstall Selected**. The queue runs one uninstaller at a time. **Stop After Current** finishes the active uninstall and leaves the rest of the queue untouched. Some programs open their own uninstall windows or require a restart.

After Windows removes a program's registration, **Review Leftovers** shows identifiable app folders, app-specific logs, settings in the registry, startup entries, and shortcuts. Select the items you want to permanently delete. Review can be reopened after restarting the app or Windows. **Run as Administrator** is available for protected application locations. Cleanup targets identifiable application data and preserves shared locations and Windows audit and event logs.

## Prepare a release

Set the new `Version` in `FileViewer.csproj` and run:

```powershell
.\Build\Publish-Release.ps1
```

The script builds the Windows x64 ZIP, Setup executable, and standalone MSI, then writes `Build/latest.json`. Commit the packages and manifest together on `main` so the update check can offer the new version. Update the download links above to match the release.
