; Insta Stream 1.0 Broadcast Playout & Live NDI Automation Console - Windows Setup Script

#define AppName "Insta Stream"
#define AppVersion "1.0.10"
#define AppFullVersion "1.0.10.0"
#define AppPublisher "Rawaz"
#define AppContact "rawazaziz8@gmail.com"
#define AppExeName "InstaStream.UI.exe"

[Setup]
AppId={{8D6B4A27-9F1E-4C2B-B8A5-3F19D2E6C104}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL=mailto:{#AppContact}
AppSupportURL=mailto:{#AppContact}
AppUpdatesURL=mailto:{#AppContact}
AppContact={#AppContact}
AppCopyright=Copyright (C) 2026 {#AppPublisher}.
VersionInfoVersion={#AppFullVersion}
VersionInfoCompany={#AppPublisher}
VersionInfoDescription={#AppName} {#AppVersion} Setup
VersionInfoProductName={#AppName}
VersionInfoProductVersion={#AppVersion}
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
AllowNoIcons=yes
PrivilegesRequired=admin
PrivilegesRequiredOverridesAllowed=dialog commandline
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
SetupIconFile=..\src\InstaStream.UI\Assets\instastream.ico
UninstallDisplayIcon={app}\{#AppExeName}
UninstallDisplayName={#AppName} {#AppVersion}
WizardStyle=modern
WizardImageFile=assets\wizard-large.bmp
WizardSmallImageFile=assets\wizard-small.bmp
WizardImageStretch=yes
OutputDir=output
OutputBaseFilename=InstaStreamSetup-1.0.10-x64
Compression=lzma2/normal
SolidCompression=no
CloseApplications=yes
RestartApplications=yes
DisableWelcomePage=no
LicenseFile=..\LICENSE.txt

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Types]
Name: "full"; Description: "Complete Broadcast Installation (Recommended)"
Name: "compact"; Description: "Core Playout Engine Only (Without FFmpeg Stream Tool)"
Name: "custom"; Description: "Custom Installation"; Flags: iscustom

[Components]
Name: "core"; Description: "Insta Stream 1.0 Console (.NET 8 Self-Contained, SkiaSharp CG, SQLite, Web Remote)"; Types: full compact custom; Flags: fixed
Name: "ffmpeg"; Description: "FFmpeg Media & Alpha-CG Decoder (RTMP / SRT / HLS / RTSP Streams & .mov Overlays)"; Types: full custom
Name: "vcredist"; Description: "Microsoft Visual C++ 2015-2022 Redistributable (x64)"; Types: full compact custom

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "firewallrule"; Description: "Allow LAN Web Remote Console (TCP port 5080) through Windows Firewall"; GroupDescription: "Network & Remote Control:"; Check: IsAdminInstallMode

[Files]
Source: "staging\app\*"; Excludes: "ffmpeg.exe"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Components: core
Source: "..\LICENSE.txt"; DestDir: "{app}"; Flags: ignoreversion; Components: core
Source: "staging\app\ffmpeg.exe"; DestDir: "{app}"; Flags: ignoreversion; Components: ffmpeg
Source: "prereqs\vc_redist.x64.exe"; DestDir: "{tmp}"; Flags: deleteafterinstall; Components: vcredist; Check: NeedsVcRedistX64

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"; IconFilename: "{app}\{#AppExeName}"; Comment: "Launch Insta Stream 1.0 Broadcast Playout Console"
Name: "{group}\License Agreement"; Filename: "{app}\LICENSE.txt"; Comment: "Insta Stream Software License Agreement"
Name: "{group}\Uninstall {#AppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; IconFilename: "{app}\{#AppExeName}"; Tasks: desktopicon; Comment: "Insta Stream 1.0 Broadcast Playout Console"

[Registry]
Root: HKA; Subkey: "Software\{#AppName}"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\{#AppName}"; ValueType: string; ValueName: "Version"; ValueData: "{#AppVersion}"
Root: HKA; Subkey: "Software\{#AppName}"; ValueType: string; ValueName: "InstallPath"; ValueData: "{app}"
Root: HKA; Subkey: "Software\{#AppName}"; ValueType: string; ValueName: "Publisher"; ValueData: "{#AppPublisher}"
Root: HKA; Subkey: "Software\{#AppName}"; ValueType: string; ValueName: "Contact"; ValueData: "{#AppContact}"
Root: HKA; Subkey: "SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{#AppExeName}"; ValueType: string; ValueName: ""; ValueData: "{app}\{#AppExeName}"; Flags: uninsdeletekey
Root: HKA; Subkey: "SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{#AppExeName}"; ValueType: string; ValueName: "Path"; ValueData: "{app}"

[Run]
Filename: "{tmp}\vc_redist.x64.exe"; Parameters: "/install /quiet /norestart"; StatusMsg: "Installing Microsoft Visual C++ 2015-2022 Redistributable (x64)..."; Components: vcredist; Check: NeedsVcRedistX64; Flags: waituntilterminated
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""Insta Stream Web Remote (TCP 5080)"" dir=in action=allow protocol=TCP localport=5080 program=""{app}\{#AppExeName}"" enable=yes"; StatusMsg: "Configuring Windows Firewall for Web Remote Console..."; Tasks: firewallrule; Check: IsAdminInstallMode; Flags: runhidden waituntilterminated
Filename: "{app}\{#AppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(AppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""Insta Stream Web Remote (TCP 5080)"""; RunOnceId: "RemoveInstaStreamFirewall"; Check: IsAdminInstallMode; Flags: runhidden

[Code]
function NeedsVcRedistX64(): Boolean;
var
  Installed: Cardinal;
begin
  Result := True;
  if RegQueryDWordValue(HKLM64, 'SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64', 'Installed', Installed) then
  begin
    if Installed = 1 then
      Result := False;
  end;
end;

function IsNdiRuntimePresent(): Boolean;
begin
  Result :=
    FileExists(ExpandConstant('{commonpf64}\NDI\NDI 6 Runtime\v6\Processing.NDI.Lib.x64.dll')) or
    FileExists(ExpandConstant('{commonpf64}\NDI\NDI 5 Runtime\v5\Processing.NDI.Lib.x64.dll')) or
    FileExists(ExpandConstant('{commonpf64}\NDI\NDI 4 Runtime\v4\Processing.NDI.Lib.x64.dll')) or
    FileExists(ExpandConstant('{commonpf64}\NDI\NDI 6 Tools\Runtime\Processing.NDI.Lib.x64.dll')) or
    FileExists(ExpandConstant('{commonpf64}\NDI\NDI 5 Tools\Runtime\Processing.NDI.Lib.x64.dll')) or
    FileExists(ExpandConstant('{commonpf64}\NDI\NDI 6 SDK\Bin\x64\Processing.NDI.Lib.x64.dll')) or
    FileExists(ExpandConstant('{commonpf32}\vMix\ndi\x64\Processing.NDI.Lib.dll'));
end;

function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo,
  MemoComponentsInfo, MemoGroupInfo, MemoTasksInfo: String): String;
var
  S: String;
begin
  S := '';
  if MemoDirInfo <> '' then
    S := S + MemoDirInfo + NewLine + NewLine;
  if MemoComponentsInfo <> '' then
    S := S + MemoComponentsInfo + NewLine + NewLine;
  if MemoTasksInfo <> '' then
    S := S + MemoTasksInfo + NewLine + NewLine;

  S := S + 'Runtime & Dependency Verification:' + NewLine;
  S := S + Space + '- .NET 8 Desktop & ASP.NET Runtime: Self-Contained (Included)' + NewLine;
  S := S + Space + '- FFmpeg Stream / Alpha-CG Codec Engine: Bundled (ffmpeg.exe)' + NewLine;
  if NeedsVcRedistX64() then
    S := S + Space + '- Visual C++ 2015-2022 x64 Runtime: Will be installed automatically' + NewLine
  else
    S := S + Space + '- Visual C++ 2015-2022 x64 Runtime: Already installed on this PC' + NewLine;
#ifexist "staging\app\Processing.NDI.Lib.x64.dll"
  S := S + Space + '- NDI Runtime (Vizrt): Bundled (Processing.NDI.Lib.x64.dll)' + NewLine;
#else
  if IsNdiRuntimePresent() then
    S := S + Space + '- NDI Runtime (Vizrt): Detected on this PC and ready' + NewLine
  else
    S := S + Space + '- NDI Runtime (Vizrt): Optional (download from https://ndi.video/tools/)' + NewLine;
#endif

  Result := S;
end;
