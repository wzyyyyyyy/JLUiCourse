; JLUiCourse (Selection Groups) -- Independent Inno Setup 6 installer script
; Based on modern Windows 11 wizard UX, custom directory selection, and zh/en localization.
; Intentionally omits: autostart, scheduled tasks, taskkill/force-close, and personal paths.
; Uses a dedicated AppId and install directory so existing JLUiCourse installations are never overwritten.

#define MyAppName "JLUiCourse (Selection Groups)"
#define MyAppShortName "JLUiCourse-SelectionGroups"
#define MyAppExeName "iCourse.exe"
#define MyAppPublisher "hZsFN (unofficial fork build)"
#define MyAppURL "https://github.com/hZsFN/JLUiCourse"
#define MyUpstreamURL "https://github.com/wzyyyyyyy/JLUiCourse"

#ifndef AppVersion
  #define AppVersion "1.3.0"
#endif

#ifndef RepoRoot
  #define RepoRoot AddBackslash(SourcePath) + "..\.."
#endif

#ifndef PublishDir
  #define PublishDir RepoRoot + "\out\selection-groups-" + AppVersion + "\win-x64"
#endif

#ifndef OutputDirPath
  #define OutputDirPath RepoRoot + "\out\selection-groups-" + AppVersion + "\installer"
#endif

[Setup]
; Unique AppId GUID isolated from upstream JLUiCourse and unrelated apps.
AppId={{E2E4A645-D24D-4AEC-A681-79C185D8C91A}
AppName={#MyAppName}
AppVersion={#AppVersion}
AppVerName={#MyAppName} {#AppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyUpstreamURL}/releases
VersionInfoVersion={#AppVersion}.0
VersionInfoDescription={#MyAppName} Setup
VersionInfoCompany={#MyAppPublisher}
VersionInfoCopyright=GPL-3.0-only
DefaultDirName={autopf}\{#MyAppShortName}
DefaultGroupName={#MyAppShortName}
AllowNoIcons=yes
DisableProgramGroupPage=yes
DisableDirPage=no
UsePreviousAppDir=yes
LicenseFile={#RepoRoot}\LICENSE.txt
OutputDir={#OutputDirPath}
OutputBaseFilename=iCourse-{#AppVersion}-win-x64-selection-groups-setup
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern dynamic windows11
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
CloseApplications=no
RestartApplications=no
MinVersion=10.0
SetupLogging=yes

[Languages]
Name: "zh"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
Name: "en"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
zh.DesktopIconDesc=创建桌面快捷方式
zh.AdditionalIconsGroup=附加任务：
zh.UninstallShortcutName=卸载 {#MyAppName}
en.DesktopIconDesc=Create a desktop shortcut
en.AdditionalIconsGroup=Additional tasks:
en.UninstallShortcutName=Uninstall {#MyAppName}

[Tasks]
Name: "desktopicon"; Description: "{cm:DesktopIconDesc}"; GroupDescription: "{cm:AdditionalIconsGroup}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#RepoRoot}\LICENSE.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#RepoRoot}\README.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"
Name: "{group}\{cm:UninstallShortcutName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Tasks: desktopicon

; Intentionally no [Run] (no autostart or post-install auto-launch),
; no [UninstallRun], and no process-killing [Code].
