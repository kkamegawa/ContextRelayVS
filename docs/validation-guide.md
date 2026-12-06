# Visual Studio Options Registration - Validation Guide

## Prerequisites
- Visual Studio 2022 (version 17.9+) or Visual Studio 2026 Insider
- The generated VSIX file: `ContextRelay.VSExtension.vsix`

## Installation Steps

### Option 1: Using Visual Studio Extension Manager
1. Open Visual Studio
2. Go to **Extensions** > **Manage Extensions**
3. Click **⚙️ Settings** (gear icon) in the top right
4. Select **Install from VSIX**
5. Navigate to `C:\temp\ContextRelay.VSExtension.vsix` and select it
6. Follow the prompts to install and restart VS

### Option 2: Using Visual Studio Experimental Instance (Development)
```powershell
$vsixPath = 'C:\temp\ContextRelay.VSExtension.vsix'
$expInstanceId = '18.0_24b3d224Exp'
$vsDevCmd = 'C:\Program Files\Microsoft Visual Studio\2026\Enterprise\Common7\IDE\devenv.exe'

# Install the extension to the Experimental Instance
& $vsDevCmd /rootsuffix Exp /Install $vsixPath
```

## Verification Checklist

### 1. Options Page Visibility
- [ ] Open Visual Studio
- [ ] Go to **Tools** > **Options**
- [ ] Expand the tree on the left
- [ ] Verify **ContextRelay** appears as a category
- [ ] Verify **General** sub-item appears under ContextRelay
- [ ] Click on ContextRelay > General and verify the property grid displays

### 2. Settings Properties
Verify all settings are displayed in the Options page:
- [ ] **General**: Max Results, Output Directory, UI Language
- [ ] **Chat**: Enable Chat Preview, Maximum attached files (default 5), Attach active editor (default off), Stream chat responses (default on)
- [ ] **Diagnostics**: Enable Graph Debug Logging, Enable Work IQ Debug Logging
- [ ] **Privacy**: Allow local file context for Work IQ
- [ ] **Authentication**: Client ID, Tenant ID, Cloud Environment, Custom Endpoints, Use Broker
- [ ] **Caching**: Cache TTL, Cache Max Entries, Persist Workspace State
- [ ] **Search sources**: Mail, Teams, SharePoint, OneDrive, Connectors, OneNote, Planner, Todo enabled/disabled toggles

### 3. Tools > Options Registration
- [ ] Open **Tools** > **Options** > **Search**
- [ ] Type "contextrelay" or "settings" in the search box
- [ ] Verify **ContextRelay > General** appears in search results
- [ ] Verify the description mentions "ContextRelay options"
- > **Note**: The extension uses the legacy Tools > Options page (not Unified Settings). `IsInUnifiedSettings` is forced to `0` to keep the page visible in Visual Studio 18.

### 4. JSON Settings Persistence
- [ ] In the Options page, change at least one setting (e.g., Max Results to 20)
- [ ] Click **OK** to save
- [ ] Open **File Explorer** and navigate to `%AppData%\ContextRelay\`
- [ ] Verify `settings.json` file exists
- [ ] Open `settings.json` and verify the changed setting is persisted (e.g., `"MaxResults": 20`)
- [ ] Close and reopen Visual Studio
- [ ] Go to **Tools** > **Options** > **ContextRelay** > **General**
- [ ] Verify the setting retained the value from the JSON file

### 5. ActivityLog Diagnostics
If the Options page does not appear, diagnose using ActivityLog:

```powershell
# For the Experimental Instance
$activityLog = 'C:\Users\KazushiKamegawa\AppData\Local\Microsoft\VisualStudio\18.0_24b3d224Exp\ActivityLog.xml'

# Or for the main instance
$activityLog = 'C:\Users\KazushiKamegawa\AppData\Local\Microsoft\VisualStudio\18.0_e706f682\ActivityLog.xml'

# Open and search for errors
Get-Content $activityLog | Select-String -Pattern "Error|ContextRelay|Package"
```

Look for:
- [ ] No "Package not loaded" errors for ContextRelay
- [ ] No "Failed to load" errors for ContextRelayOptionsPackage
- [ ] No registry access errors for `HKCU\Software\Microsoft\VisualStudio\18.0\ToolsOptionsPages\ContextRelay`

### 6. Tool Window Integration
- [ ] Verify that the ContextRelay tool window still displays (**View** > **Other Windows** > **ContextRelay**)
- [ ] Verify that changes made in Options page do not break tool window functionality
- [ ] Make a change in the Options page, save, and verify the tool window reflects the change

## SharePoint Embedded validation

### Before you start

- The Experimental Instance and the released extension read the same `%AppData%\ContextRelay\settings.json` and `%LocalAppData%\ContextRelay\shared\` files. **Disable the released extension while validating** a development build.
- The shared store uses schema version 2. The first run of this build resets pins, chat history and the handoff index once; there is no migration.
- Complete the SharePoint Embedded prerequisites in [tenant_admin_quickstart.md](tenant_admin_quickstart.md) for the app registration you use.
- Keep `.contextrelay/` out of Git: handoff documents can contain Embedded extracts.

### Options page

- [ ] **Tools > Options > ContextRelay** lists both **General** and **SharePoint Embedded**
- [ ] The Embedded page shows the prerequisites notice and, for a non-Global cloud, a warning
- [ ] Sources can be added, edited and removed; the list shows name, shortened ID and state
- [ ] An empty or duplicate name and an invalid or duplicate container type ID block Apply with a message at the field
- [ ] Cancel discards edits, and reopening the page shows the saved values
- [ ] Changing both pages and selecting **OK** once keeps both sets of changes

### `/embedded`

- [ ] `/embedded` is not suggested while Embedded is disabled, the cloud is not Global or no valid source is enabled
- [ ] One source is selected automatically; several sources show a selector with friendly names only; Esc clears the selection
- [ ] Results show the source name, the Preview badge and, when present, the sensitivity label; Preview shows every extract and Copy copies it
- [ ] Pinned Embedded text is used by plain chat, `/ask` and handoff documents, and not by `/workiq`
- [ ] Without consent for `FileStorageContainer.Selected`, `/embedded` shows the consent guidance and `/mail` still works
- [ ] Stop cancels a running request

### Tool window

- [ ] `Chat`, `Results` and `Pins` tabs switch on send and search, and inactive tabs show new-item counts
- [ ] Enter sends, Shift+Enter inserts a line break, and Enter that confirms an IME conversion does not send
- [ ] Markdown answers show headings, lists, quotes, code and tables as selectable text; links are listed below the answer
- [ ] The mouse wheel scrolls the chat list over body text, code blocks and tables
- [ ] Tab and Shift+Tab leave long answers without stopping in each block, and focus indicators stay visible
- [ ] No horizontal scrolling at 320 px in English and Japanese, with Light, Dark, Blue and High Contrast themes

### Development MCP

- [ ] Each client lists only read tools from the SharePoint Embedded MCP server
- [ ] Visual Studio shows no configuration error and registers the server once; record which configuration file and state directory it used

### Tenant checks

Run these only in a tenant that is approved for the test. Record each as `pass`, `fail` or `not-run` with the missing prerequisite.

| Check | Expected |
|---|---|
| Live `/embedded` search | Extracts from the configured container type |
| Permission trimming | A user without container access gets no content from that container |
| Billing | Usage appears under the configured pay-as-you-go billing |
| Delegated `Files.Read.All` / `Sites.Read.All` | Not required for Embedded-only use; if the tenant requires them, raise a design change |

## Common Issues and Troubleshooting

### Issue: ContextRelay does not appear in Options
**Cause**: The in-proc package may not be loading
**Solution**:
1. Check ActivityLog.xml for package load errors
2. Verify VSIX contains `ContextRelay.VSExtension.Package.pkgdef`
3. Check registry: `HKEY_CURRENT_USER\Software\Microsoft\VisualStudio\18.0_*\ToolsOptionsPages\ContextRelay`
4. Restart Visual Studio with `/SafeMode` and re-install

### Issue: Settings changes are not persisted
**Cause**: JSON file may not be writable or path incorrect
**Solution**:
1. Verify write permissions on `%AppData%\ContextRelay\` folder
2. Check for JSON file format errors: `Get-Content -Raw $env:APPDATA\ContextRelay\settings.json | ConvertFrom-Json`
3. Manually delete `settings.json` and restart VS to regenerate with defaults

### Issue: UI Language doesn't change
**Cause**: UI Language normalization or cache issue
**Solution**:
1. Verify `UiLanguage` value in `settings.json` is valid ("en", "ja", "auto", etc.)
2. Restart Visual Studio to apply UI language changes
3. Check ActivityLog for language initialization errors

### Issue: Install fails with "strong name validation failed (0x8013141A)"
Double-clicking the VSIX fails during initialization with:

```
System.TypeInitializationException: 'Microsoft.VisualStudio.ExtensionManager.Utilities' ...
 ---> System.IO.FileLoadException: Could not load 'Microsoft.VisualStudio.Interop, Version=18.0.0.0, ... PublicKeyToken=b03f5f7f11d50a3a' ... strong name validation failed. (0x8013141A)
```

**Cause**: This is **not** a problem with this VSIX. Some VS 2026 Canary builds ship a
**delay-signed** `Microsoft.VisualStudio.Interop.dll` inside the standalone
`VSIXInstaller.exe` component. The failure happens in the SKU-compatibility check
(`IsExtensionIncompatibleWithSku`) *before* the VSIX payload is examined, so any VSIX
fails the same way on that build. The IDE's own copy of the same assembly is correctly
signed; only the installer-side copy is affected.

**Confirm the cause** (read-only):
```powershell
$sn = 'C:\Program Files (x86)\Microsoft SDKs\Windows\v10.0A\bin\NETFX 4.6.2 Tools\sn.exe'
$installerInterop = 'C:\Program Files (x86)\Microsoft Visual Studio\Installer\resources\app\ServiceHub\Services\Microsoft.VisualStudio.Setup.Service\VsixInstaller\Microsoft.VisualStudio.Interop.dll'
& $sn -vf $installerInterop   # "delay-signed or test-signed" => this issue
```

**Solution** (in order of preference):
1. **Update or Repair VS 2026 Canary** via the Visual Studio Installer so the installer
   component re-lays a properly signed `Microsoft.VisualStudio.Interop.dll`. This is the
   clean fix.
2. **Install from inside the IDE** instead of double-clicking: **Extensions** >
   **Manage Extensions** > **Install from VSIX**. The IDE uses its own (valid) copy of
   the assembly, so this path often succeeds.
3. Report the build defect to https://developercommunity.visualstudio.com (include the
   VS build number and the `sn -vf` output).

Do not manually replace files under the Visual Studio Installer directory; that is an
unsupported modification that can leave the installer inconsistent with its component
catalog and may be reverted or broken by servicing.

## Additional Documentation
- [Microsoft Learn: Create Extensions](https://learn.microsoft.com/en-us/visualstudio/extensibility/creating-an-extension-with-a-vspackage)
- [VSSDK: ProvideOptionPage attribute](https://learn.microsoft.com/en-us/dotnet/api/microsoft.visualstudio.shell.provideoptionpageattribute)
- [VSSDK: Unified Settings](https://learn.microsoft.com/en-us/visualstudio/extensibility/unified-settings)
