# Deep Cleaner

Deep Cleaner is a Windows desktop uninstaller and leftover scanner. Extract **DeepCleaner-Windows-x64.zip**, then open **DeepCleaner.exe** from the extracted folder on Windows 10 or 11 (x64). Keep the bundled DLLs and the **ui** folder beside the executable. The interactive Three.js header uses the Microsoft Edge WebView2 Runtime.

## Uninstall an app

Select an app, click **Uninstall**, and choose a mode.

| Mode | What it does |
| --- | --- |
| Only uninstall app | Runs the app's registered uninstaller. |
| Uninstall and review leftover files | Runs the uninstaller, then shows matching files and folders for review. |
| Complete clean | Runs the uninstaller, then shows matching files, folders, and registry keys for review. |

Check the items you want to remove and confirm. Windows sends eligible files and folders to the Recycle Bin. Empty the relevant Recycle Bin items to reclaim the space. Registry keys are exported before deletion. Click **Registry backups** to see those exports.

## Inspect installed and removed apps

- Click **App info** to inspect an installed app without enabling removal. The scan can show its Windows uninstall registration, registered install location or icon, and matching files and keys.
- Click **Find removed app** if you removed the app in Windows Settings. Enter its app or folder name and, if known, its publisher.
- Look for **Hidden File** or **Hidden Folder** in the results. Select a result and click **View details** to see its match reason, paths inside folders, or registry subkeys and value names.
- Use **Copy path** or **Export report** to keep a record of what the scan found.

The scan uses Windows registration and app-name matches in common installation, application-data, Start Menu, and Software registry locations. It can miss files and keys in custom or protected locations. Inspection-only matches are displayable but cannot be checked for cleanup. Registry and folder detail views display up to approximately 10,000 lines. Microsoft Store package uninstall is outside this version's scope.

## CLI tools and AI skills

Click **CLI tools and skills** to see globally installed npm command-line packages, such as OpenCode, and skill folders used by OpenCode and Antigravity. The list includes the package version or skill source and its full location. Use **Scan a project** to inspect skills in a selected project folder.

Choose **Remove selected** to uninstall a global npm package through npm or recycle a standalone skill folder. Removing a linked skill removes its entry and keeps the target folder. Manage Antigravity plugin-bundled skills through their parent plugin. npm packages and skills are selected separately. The CLI inventory covers global npm packages with command entries. Other package-manager installs can appear in the desktop list if they have Windows uninstall registrations.

## Build from source

From PowerShell in the project folder, run:

```powershell
.\Build.ps1
```

The x64 build uses .NET Framework, WebView2 SDK 1.0.4370.26, and Three.js 0.187.0. The distributable ZIP contains the executable, WebView2 DLLs, UI assets and their license files. The WebView2 Runtime itself is provided by Windows or Microsoft.
