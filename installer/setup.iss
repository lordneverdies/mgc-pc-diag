; Inno Setup script for MGC PC Diagnostics. Built by CI: iscc /DAppVersion=x.y.z /DSourceDir=..\publish setup.iss
#ifndef AppVersion
  #define AppVersion "0.5.2"
#endif
#ifndef SourceDir
  #define SourceDir "..\publish"
#endif

[Setup]
AppId={{6C1F7A52-3E0B-4C1D-9A51-7D8C2F1B9E43}
AppName=MGC PC Diagnostics
AppVersion={#AppVersion}
AppPublisher=Marsupy Gaming Club
DefaultDirName={autopf}\MGC PC Diagnostics
DefaultGroupName=MGC PC Diagnostics
DisableProgramGroupPage=yes
OutputBaseFilename=MGC-PC-Diagnostics-Setup
OutputDir=..\publish
Compression=lzma2/max
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
UninstallDisplayIcon={app}\MGC PC Diagnostics.exe
WizardStyle=modern

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Shortcuts:"

[Files]
Source: "{#SourceDir}\MGC PC Diagnostics.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceDir}\mgc-diag.exe"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\MGC PC Diagnostics"; Filename: "{app}\MGC PC Diagnostics.exe"
Name: "{group}\MGC PC Diagnostics (console)"; Filename: "{app}\mgc-diag.exe"
Name: "{autodesktop}\MGC PC Diagnostics"; Filename: "{app}\MGC PC Diagnostics.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\MGC PC Diagnostics.exe"; Description: "Open MGC PC Diagnostics now"; Flags: nowait postinstall skipifsilent

[UninstallRun]
; Remove the black box start-up task if it was turned on.
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /TN ""MGC PC Diagnostics Black Box"" /F"; Flags: runhidden; RunOnceId: "RemoveBlackBoxTask"
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /TN ""MGC PC Diagnostics Power Cap"" /F"; Flags: runhidden; RunOnceId: "RemovePowerCapTask"
