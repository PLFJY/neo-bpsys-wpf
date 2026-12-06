; SmartBP full installer.

#include "SmartBpManagedAssetDefines.generated.issinc"

#ifndef SmartBpModuleArchiveSize
#define SmartBpModuleArchiveSize 0
#endif

#define MyAppName "neo-bpsys-wpf"
#define AppExePath "..\build\neo-bpsys-wpf\neo-bpsys-wpf.exe"
#define MyAppVersion GetVersionNumbersString(AppExePath)
#define AppProductTextVersion GetStringFileInfo(AppExePath, "ProductVersion")
#define MyAppPublisher "PLFJY"
#define MyAppURL "https://bpsys.plfjy.top/"
#define MyAppExeName "neo-bpsys-wpf.exe"
#define BpuiIconName "bpui_icon.ico"

[Setup]
AppId={{842859C0-E6A4-4997-BA10-0933EC09444F}}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName}-{#AppProductTextVersion}
VersionInfoVersion={#MyAppVersion}
VersionInfoProductTextVersion={#AppProductTextVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}
AppMutex={#MyAppName}
DefaultDirName={autopf}\{#MyAppName}
UninstallDisplayIcon={app}\{#MyAppExeName}
DisableWelcomePage=no
DisableReadypage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
WizardImageFile=侧图186x356.bmp
WizardSmallImageFile=顶图54x54.bmp
DisableProgramGroupPage=yes
LicenseFile=License.txt
OutputDir=..\build\
OutputBaseFilename=neo-bpsys-wpf_Installer_full
SetupIconFile=..\neo-bpsys-wpf\favicon.ico
SolidCompression=yes
WizardStyle=modern

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
chinesesimplified.SmartBpUnsafePath=该路径不适合作为 SmartBP 模块目录。请选择独立的用户目录。
english.SmartBpUnsafePath=This path is not suitable for SmartBP. Choose a separate user directory.
chinesesimplified.SmartBpTargetUnowned=目标目录非空且无法确认属于 SmartBP。请选择新的空目录，或选择已有的 SmartBP 模块目录。
english.SmartBpTargetUnowned=The target is non-empty and cannot be confirmed as a SmartBP module directory. Choose a new empty directory or an existing SmartBP module directory.
chinesesimplified.UserDataCurrentAccount=是否删除当前 Windows 账户的用户数据？(包括日志、自定义 UI、设置、插件、SmartBP OCR 模型和 Runtime)
english.UserDataCurrentAccount=Delete this Windows account's user data? (including logs, custom UI, settings, plugins, SmartBP OCR models and runtimes)
chinesesimplified.SmartBpTargetSpaceUnknown=无法检查模块目标卷的可用空间。请检查目标磁盘后重试。
english.SmartBpTargetSpaceUnknown=Could not check free space on the SmartBP target volume. Check the target drive and try again.
chinesesimplified.SmartBpTargetSpaceInsufficient=模块目标卷空间不足。目标：%1；需要约 %2 字节；当前可用 %3 字节。
english.SmartBpTargetSpaceInsufficient=The SmartBP target volume does not have enough free space. Target: %1; required: about %2 bytes; available: %3 bytes.

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: checkablealone

[Files]
Source: "..\build\neo-bpsys-wpf\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion
; CUDA 依赖和下载缓存归模块管理，完整安装包更新也不能覆盖已下载的文件。
Source: "..\build\neo-bpsys-wpf\*"; DestDir: "{app}"; Excludes: "{#SmartBpManagedAssetExcludes}"; Flags: ignoreversion recursesubdirs createallsubdirs
; Put the signed module archive on the selected module volume so C:\TEMP does not need space for the full archive.
Source: "..\build\SmartBpModule.7z"; DestDir: "{code:GetSmartBpInstallerStagingDir}"; Flags: ignoreversion
Source: "..\build\SmartBpModuleManifest.json"; DestDir: "{code:GetSmartBpInstallerStagingDir}"; Flags: ignoreversion
Source: "..\build\SmartBpModuleManifest.json.sig"; DestDir: "{code:GetSmartBpInstallerStagingDir}"; Flags: ignoreversion
Source: "..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion

; Dependency installer is included; InitializeSetup skips it only under Wine.
#include "InnoDependencyInstaller\CodeDependencies.iss"

[Code]

var
  SmartBpInstallExitCode: Integer;
  SmartBpDirPage: TInputDirWizardPage;
  SmartBpDirPageCreated: Boolean;
  SmartBpModuleDirValue: string;
  SmartBpInstallerStagingDir: string;

function TryReadSmartBpModuleRootFromState(var ModuleRoot: string): Boolean; forward;
function SmartBpIsUnsafeModulePath(Value, AppDir: string): Boolean; forward;
function SmartBpIsSafeInstallTarget(Value, AppDir: string): Boolean; forward;
function GetSmartBpInstallerStagingDir(Param: string): string; forward;
function SmartBpPathHasReparsePoint(Value: string): Boolean; forward;
function SmartBpDirectoryIsEmpty(ModuleRoot: string): Boolean; forward;
function SmartBpAcquireModuleLifecycleMutex(var MutexHandle: LongWord): Boolean; forward;
procedure SmartBpReleaseModuleLifecycleMutex(var MutexHandle: LongWord); forward;
procedure SmartBpRemoveOwnedModuleFiles(ModuleRoot: string; DeleteUserAssets: Boolean); forward;
procedure SmartBpDeleteKnownCurrentAccountData(); forward;
function GetCurrentProcessId(): LongWord; external 'GetCurrentProcessId@kernel32.dll stdcall';
function GetTickCount(): LongWord; external 'GetTickCount@kernel32.dll stdcall';

function IsWine: Boolean;
begin
  Result := RegKeyExists(HKCU, 'Software\Wine') or RegKeyExists(HKLM, 'Software\Wine');
end;

function GetDefaultSmartBpModuleDir(): string;
begin
  Result := ExpandConstant('{localappdata}\neo-bpsys-wpf\Components\SmartBpModule');
end;

function IsSameOrChildPath(Child: string; Parent: string): Boolean;
var
  NormalChild, NormalParent: string;
begin
  NormalChild := Lowercase(AddBackslash(RemoveBackslash(Child)));
  NormalParent := Lowercase(AddBackslash(RemoveBackslash(Parent)));
  Result := (NormalParent <> '\') and (Pos(NormalParent, NormalChild) = 1);
end;

function IsUnsafeSmartBpPath(Value: string): Boolean;
begin
  Result := SmartBpIsUnsafeModulePath(Value, WizardDirValue);
end;

function SmartBpEstimateDirectorySize(CurrentPath: string): Int64;
var
  FindRec: TFindRec;
  EntryPath: string;
begin
  Result := 0;
  if not DirExists(CurrentPath) then
    exit;
  if SmartBpPathHasReparsePoint(CurrentPath) then
    RaiseException('Cannot estimate existing SmartBP target size because it contains a reparse point.');
  if not FindFirst(AddBackslash(CurrentPath) + '*', FindRec) then
    exit;
  try
    repeat
      if (FindRec.Name <> '.') and (FindRec.Name <> '..') then
      begin
        EntryPath := AddBackslash(CurrentPath) + FindRec.Name;
        if (FindRec.Attributes and $400) <> 0 then
          RaiseException('Cannot estimate existing SmartBP target size because it contains a reparse point: ' + EntryPath)
        else if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
          Result := Result + SmartBpEstimateDirectorySize(EntryPath)
        else
          Result := Result + (Int64(FindRec.SizeHigh) shl 32) + Int64(FindRec.SizeLow);
      end;
    until not FindNext(FindRec);
  finally
    FindClose(FindRec);
  end;
end;

// 软件更新默认沿用宿主记录的模块根目录，保留该位置的 CUDA 依赖。
function GetInitialSmartBpModuleDir(): string;
var
  ExistingRoot: string;
  RequestedRoot: string;
begin
  RequestedRoot := ExpandConstant('{param:SMARTBPMODULEDIR|}');
  if RequestedRoot <> '' then
  begin
    Result := ExpandFileName(RequestedRoot);
    exit;
  end;

  if TryReadSmartBpModuleRootFromState(ExistingRoot) then
  begin
    if not IsUnsafeSmartBpPath(ExistingRoot) and
       SmartBpIsSafeInstallTarget(ExistingRoot, WizardDirValue) then
    begin
      Result := ExistingRoot;
      exit;
    end;
  end;

  Result := GetDefaultSmartBpModuleDir();
end;

function GetSmartBpModuleDir(Param: string): string;
begin
  if SmartBpDirPageCreated then
    Result := SmartBpDirPage.Values[0]
  else
    Result := SmartBpModuleDirValue;
end;

procedure InitializeWizard();
begin
  Log('InitializeWizard: begin.');

  SmartBpModuleDirValue := GetInitialSmartBpModuleDir();

  if WizardSilent or IsWine then
  begin
    Log('Wine or silent mode detected: skipping license radio pre-check and SmartBP input page creation.');
    SmartBpDirPageCreated := False;
  end
  else
  begin
    WizardForm.LICENSEACCEPTEDRADIO.checked := true;

    SmartBpDirPage := CreateInputDirPage(
      wpSelectDir,
      'SmartBP 模块安装位置',
      '选择 SmartBP 模块安装目录',
      '请选择独立的用户目录。不要选择已有其他文件的目录、Program Files、Windows、System32 或磁盘根目录。',
      False,
      '');
    SmartBpDirPage.Add('');
    SmartBpDirPage.Values[0] := SmartBpModuleDirValue;
    SmartBpDirPageCreated := True;
  end;

  Log('InitializeWizard: end. SmartBP module dir=' + GetSmartBpModuleDir(''));
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if SmartBpDirPageCreated and (CurPageID = SmartBpDirPage.ID) then
  begin
    if IsUnsafeSmartBpPath(SmartBpDirPage.Values[0]) then
    begin
      MsgBox(CustomMessage('SmartBpUnsafePath'), mbError, MB_OK);
      Result := False;
    end
    else if not SmartBpIsSafeInstallTarget(SmartBpDirPage.Values[0], WizardDirValue) then
    begin
      MsgBox(CustomMessage('SmartBpTargetUnowned'), mbError, MB_OK);
      Result := False;
    end;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): string;
var
  StagingDir, TargetRoot: string;
  FreeBytes, TotalBytes, RequiredBytes: Int64;
  ExistingTargetBytes: Int64;
begin
  Result := '';
  if IsUnsafeSmartBpPath(GetSmartBpModuleDir('')) then
    Result := CustomMessage('SmartBpUnsafePath')
  else if not SmartBpIsSafeInstallTarget(GetSmartBpModuleDir(''), WizardDirValue) then
    Result := CustomMessage('SmartBpTargetUnowned');
  if Result <> '' then
    exit;

  TargetRoot := ExpandFileName(GetSmartBpModuleDir(''));
  StagingDir := GetSmartBpInstallerStagingDir('');
  if {#SmartBpModuleArchiveSize} <= 0 then
  begin
    Result := CustomMessage('SmartBpTargetSpaceUnknown');
    exit;
  end;
  { One installer staging archive plus cache, extraction, candidate and rollback room. }
  ExistingTargetBytes := SmartBpEstimateDirectorySize(TargetRoot);
  RequiredBytes := ({#SmartBpModuleArchiveSize} * 6) + ExistingTargetBytes + 256 * 1024 * 1024;
  if not GetSpaceOnDisk64(ExtractFileDir(StagingDir), FreeBytes, TotalBytes) then
    Result := CustomMessage('SmartBpTargetSpaceUnknown')
  else if FreeBytes < RequiredBytes then
    Result := FmtMessage(CustomMessage('SmartBpTargetSpaceInsufficient'), [TargetRoot, IntToStr(RequiredBytes), IntToStr(FreeBytes)]);
end;

function GetSmartBpInstallerStagingDir(Param: string): string;
var
  TargetRoot, ParentPath, MarkerPath, MarkerText: string;
begin
  if SmartBpInstallerStagingDir = '' then
  begin
    TargetRoot := RemoveBackslash(ExpandFileName(GetSmartBpModuleDir('')));
    ParentPath := ExtractFileDir(TargetRoot);
    if (TargetRoot = '') or (ParentPath = '') then
      RaiseException('Cannot create a target-volume staging directory for the Full Installer.');
    SmartBpInstallerStagingDir := AddBackslash(ParentPath) + '.' + ExtractFileName(TargetRoot) +
      '.smartbp-full-' + GetDateTimeString('yyyymmddhhnnss', '-', ':') + '-' +
      IntToStr(Int64(GetCurrentProcessId())) + '-' + IntToStr(Int64(GetTickCount()));
    if FileOrDirExists(SmartBpInstallerStagingDir) or not ForceDirectories(SmartBpInstallerStagingDir) then
      RaiseException('Cannot create the Full Installer staging directory on the selected module volume.');
    MarkerPath := AddBackslash(SmartBpInstallerStagingDir) + '.smartbp-full-installer-stage';
    MarkerText := 'SmartBpFullInstallerStage=v1'#10 + 'Target=' + TargetRoot;
    if not SaveStringToFile(MarkerPath, Utf8Encode(MarkerText), False) then
      RaiseException('Cannot mark the Full Installer staging directory as installer-owned.');
    Log('Created target-volume Full Installer staging directory: ' + SmartBpInstallerStagingDir);
  end;
  Result := SmartBpInstallerStagingDir;
end;

procedure CleanupSmartBpInstallerStaging();
var
  MarkerPath, MarkerText, TargetRoot, Path: string;
  MarkerBytes: AnsiString;
  I: Integer;
  Files: TStringList;
begin
  if (SmartBpInstallerStagingDir = '') or not DirExists(SmartBpInstallerStagingDir) or
     SmartBpPathHasReparsePoint(SmartBpInstallerStagingDir) then
    exit;
  TargetRoot := RemoveBackslash(ExpandFileName(GetSmartBpModuleDir('')));
  MarkerPath := AddBackslash(SmartBpInstallerStagingDir) + '.smartbp-full-installer-stage';
  MarkerText := 'SmartBpFullInstallerStage=v1'#10 + 'Target=' + TargetRoot;
  if not LoadStringFromFile(MarkerPath, MarkerBytes) or (MarkerBytes <> Utf8Encode(MarkerText)) then
  begin
    Log('Preserved Full Installer staging directory because its ownership marker did not match: ' + SmartBpInstallerStagingDir);
    exit;
  end;

  Files := TStringList.Create;
  try
    Files.Add('SmartBpModule.7z');
    Files.Add('SmartBpModuleManifest.json');
    Files.Add('SmartBpModuleManifest.json.sig');
    for I := 0 to Files.Count - 1 do
    begin
      Path := AddBackslash(SmartBpInstallerStagingDir) + Files[I];
      if FileExists(Path) and not SmartBpPathHasReparsePoint(Path) then
        DeleteFile(Path);
    end;
    if not FileExists(AddBackslash(SmartBpInstallerStagingDir) + 'SmartBpModule.7z') and
       not FileExists(AddBackslash(SmartBpInstallerStagingDir) + 'SmartBpModuleManifest.json') and
       not FileExists(AddBackslash(SmartBpInstallerStagingDir) + 'SmartBpModuleManifest.json.sig') then
      DeleteFile(MarkerPath);
    if SmartBpDirectoryIsEmpty(SmartBpInstallerStagingDir) then
      RemoveDir(SmartBpInstallerStagingDir)
    else
      Log('Preserved unexpected files in Full Installer staging directory: ' + SmartBpInstallerStagingDir);
  finally
    Files.Free;
  end;
end;

procedure DeinitializeSetup();
begin
  if SmartBpInstallExitCode = 0 then
    CleanupSmartBpInstallerStaging();
end;

function InitializeSetup: Boolean;
begin
  SmartBpInstallerStagingDir := '';
  SmartBpModuleDirValue := GetDefaultSmartBpModuleDir();
  if IsWine then
    Log('Wine environment detected: skipping dependency installation. SmartBP module dir=' + SmartBpModuleDirValue)
  else begin
    Dependency_AddDotNet100Desktop;
    Log('Dependency installation enabled (.NET Desktop Runtime 10.0). SmartBP module dir=' + SmartBpModuleDirValue);
  end;
  Result := True;
end;

function IsUnsafeSmartBpModuleDeletePath(Value: string): Boolean;
begin
  Result := SmartBpIsUnsafeModulePath(ExpandFileName(ExpandConstant(Value)), ExpandConstant('{app}'));
end;

function ExtractJsonStringValue(Json: string; Name: string): string;
var
  Key, Tail, Ch, Decoded: string;
  KeyPos, ColonPos, QuoteStart, I, UnicodeCode, LowSurrogate: Integer;
  Utf8Bytes: AnsiString;
begin
  Result := '';
  Key := '"' + Name + '"';
  KeyPos := Pos(Key, Json);
  if KeyPos = 0 then
    exit;

  Tail := Copy(Json, KeyPos + Length(Key), Length(Json));
  ColonPos := Pos(':', Tail);
  if ColonPos = 0 then
    exit;

  Tail := Copy(Tail, ColonPos + 1, Length(Tail));
  QuoteStart := Pos('"', Tail);
  if QuoteStart = 0 then
    exit;

  Tail := Copy(Tail, QuoteStart + 1, Length(Tail));
  Decoded := '';
  I := 1;
  while I <= Length(Tail) do
  begin
    Ch := Copy(Tail, I, 1);
    if Ch = '"' then
    begin
      Result := Decoded;
      exit;
    end;
    if Ch = '\' then
    begin
      I := I + 1;
      Ch := Copy(Tail, I, 1);
      case Ch of
        '"', '\', '/': Decoded := Decoded + Ch;
        'b': Decoded := Decoded + #8;
        'f': Decoded := Decoded + #12;
        'n': Decoded := Decoded + #10;
        'r': Decoded := Decoded + #13;
        't': Decoded := Decoded + #9;
        'u':
          begin
            if I + 4 > Length(Tail) then
              exit;
            UnicodeCode := StrToIntDef('$' + Copy(Tail, I + 1, 4), -1);
            if UnicodeCode < 0 then
              exit;
            if (UnicodeCode >= $D800) and (UnicodeCode <= $DBFF) then
            begin
              if (I + 10 > Length(Tail)) or (Copy(Tail, I + 5, 2) <> '\u') then
                exit;
              LowSurrogate := StrToIntDef('$' + Copy(Tail, I + 7, 4), -1);
              if (LowSurrogate < $DC00) or (LowSurrogate > $DFFF) then
                exit;
              UnicodeCode := $10000 + (UnicodeCode - $D800) * $400 + LowSurrogate - $DC00;
              I := I + 6;
            end
            else if (UnicodeCode >= $DC00) and (UnicodeCode <= $DFFF) then
              exit;

            // Pascal Script 的 Char 是单字节；通过明确的 UTF-8 字节构造 Unicode 字符。
            if UnicodeCode < $80 then
              Utf8Bytes := Chr(UnicodeCode)
            else if UnicodeCode < $800 then
              Utf8Bytes := Chr($C0 + UnicodeCode div $40) + Chr($80 + UnicodeCode mod $40)
            else if UnicodeCode < $10000 then
              Utf8Bytes := Chr($E0 + UnicodeCode div $1000) +
                Chr($80 + (UnicodeCode div $40) mod $40) + Chr($80 + UnicodeCode mod $40)
            else
              Utf8Bytes := Chr($F0 + UnicodeCode div $40000) +
                Chr($80 + (UnicodeCode div $1000) mod $40) +
                Chr($80 + (UnicodeCode div $40) mod $40) + Chr($80 + UnicodeCode mod $40);
            Decoded := Decoded + Utf8Decode(Utf8Bytes);
            I := I + 4;
          end;
      else
        exit;
      end;
    end
    else
    begin
      if Ord(Ch[1]) < 32 then
        exit;
      Decoded := Decoded + Ch;
    end;
    I := I + 1;
  end;
end;

function TryExtractJsonRawValue(Json, Name: string; var RawValue: string): Boolean;
var
  Key, Tail, Ch: string;
  KeyPos, ColonPos, StartPos, I, Depth: Integer;
  InString, Escaped: Boolean;
begin
  Result := False;
  RawValue := '';
  Key := '"' + Name + '"';
  KeyPos := Pos(Key, Json);
  if KeyPos = 0 then
    exit;
  Tail := Copy(Json, KeyPos + Length(Key), Length(Json));
  ColonPos := Pos(':', Tail);
  if ColonPos = 0 then
    exit;
  StartPos := KeyPos + Length(Key) + ColonPos;
  while (StartPos <= Length(Json)) and ((Json[StartPos] = ' ') or (Json[StartPos] = #9) or
         (Json[StartPos] = #10) or (Json[StartPos] = #13)) do
    StartPos := StartPos + 1;
  if StartPos > Length(Json) then
    exit;

  Ch := Json[StartPos];
  if Ch = '"' then
  begin
    I := StartPos + 1;
    Escaped := False;
    while I <= Length(Json) do
    begin
      Ch := Json[I];
      if Escaped then
        Escaped := False
      else if Ch = '\' then
        Escaped := True
      else if Ch = '"' then
      begin
        RawValue := Copy(Json, StartPos, I - StartPos + 1);
        Result := True;
        exit;
      end;
      I := I + 1;
    end;
    exit;
  end;

  if (Ch = '{') or (Ch = '[') then
  begin
    Depth := 0;
    InString := False;
    Escaped := False;
    for I := StartPos to Length(Json) do
    begin
      Ch := Json[I];
      if InString then
      begin
        if Escaped then
          Escaped := False
        else if Ch = '\' then
          Escaped := True
        else if Ch = '"' then
          InString := False;
      end
      else if Ch = '"' then
        InString := True
      else if (Ch = '{') or (Ch = '[') then
        Depth := Depth + 1
      else if (Ch = '}') or (Ch = ']') then
      begin
        Depth := Depth - 1;
        if Depth = 0 then
        begin
          RawValue := Copy(Json, StartPos, I - StartPos + 1);
          Result := True;
          exit;
        end;
      end;
    end;
    exit;
  end;

  I := StartPos;
  while (I <= Length(Json)) and (Json[I] <> ',') and (Json[I] <> '}') and (Json[I] <> ']') do
    I := I + 1;
  RawValue := Trim(Copy(Json, StartPos, I - StartPos));
  Result := RawValue <> '';
end;

#include "SmartBpModuleOwnership.issinc"

function TryReadSmartBpModuleRootFromState(var ModuleRoot: string): Boolean;
var
  StatePath: string;
  StateJson: AnsiString;
begin
  Result := False;
  StatePath := ExpandConstant('{userappdata}\neo-bpsys-wpf\SmartBpModuleState.json');
  if not LoadStringFromFile(StatePath, StateJson) then
    exit;

  ModuleRoot := ExtractJsonStringValue(Utf8Decode(StateJson), 'ModuleRoot');
  Result := ModuleRoot <> '';
end;

procedure DeleteSmartBpModuleDirectory(ModuleRoot: string; DeleteUserAssets: Boolean);
begin
  if ModuleRoot = '' then
    exit;

  if IsUnsafeSmartBpModuleDeletePath(ModuleRoot) then
  begin
    Log('Skipped unsafe SmartBP module directory during uninstall: ' + ModuleRoot);
    exit;
  end;

  if DirExists(ModuleRoot) then
    SmartBpRemoveOwnedModuleFiles(ModuleRoot, DeleteUserAssets);
end;

procedure DeleteSmartBpModuleOnUninstall(DeleteUserAssets: Boolean);
var
  ModuleRoot, RegistryRoot: string;
begin
  Log('SmartBP uninstall identity: User=' + GetUserNameString + ', UserAppData=' + ExpandConstant('{userappdata}'));
  if TryReadSmartBpModuleRootFromState(ModuleRoot) then
  begin
    DeleteSmartBpModuleDirectory(ModuleRoot, DeleteUserAssets);
    if RegQueryStringValue(HKCU, 'Software\neo-bpsys-wpf\SmartBpModule', 'ModuleRoot', RegistryRoot) and
       (CompareText(ExpandFileName(RegistryRoot), ExpandFileName(ModuleRoot)) <> 0) then
      Log('Ignored SmartBP registry path because it does not match this uninstall account state: ' + RegistryRoot);
  end
  else if RegQueryStringValue(HKCU, 'Software\neo-bpsys-wpf\SmartBpModule', 'ModuleRoot', RegistryRoot) then
    Log('Ignored SmartBP registry path because no state file exists for this uninstall account: ' + RegistryRoot);

  RegDeleteValue(HKCU, 'Software\neo-bpsys-wpf\SmartBpModule', 'ModuleRoot');
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ArchivePath, ManifestPath, SignaturePath, Parameters: string;
  ResultCode: Integer;
  Started: Boolean;
begin
  if CurStep = ssPostInstall then
  begin
    Log('SmartBP install identity: User=' + GetUserNameString + ', UserAppData=' + ExpandConstant('{userappdata}'));
    ArchivePath := AddBackslash(GetSmartBpInstallerStagingDir('')) + 'SmartBpModule.7z';
    ManifestPath := AddBackslash(GetSmartBpInstallerStagingDir('')) + 'SmartBpModuleManifest.json';
    SignaturePath := AddBackslash(GetSmartBpInstallerStagingDir('')) + 'SmartBpModuleManifest.json.sig';
    Parameters := '--install-smartbp-offline "' + ArchivePath + '" "' + ManifestPath + '" "' + SignaturePath + '" "' + GetSmartBpModuleDir('') + '"';
    if IsWine then
      Started := Exec(ExpandConstant('{app}\{#MyAppExeName}'), Parameters, '', SW_HIDE, ewWaitUntilTerminated, ResultCode)
    else
      Started := ExecAsOriginalUser(ExpandConstant('{app}\{#MyAppExeName}'), Parameters, '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    if not Started then
    begin
      Log('Could not start the SmartBP transaction installer as the original user. Win32 error=' + IntToStr(ResultCode));
      if ResultCode > 0 then
        SmartBpInstallExitCode := ResultCode
      else
        SmartBpInstallExitCode := 20;
      if not WizardSilent then
        MsgBox('SmartBP 安装事务未能启动。原有模块和离线修复材料已保留，请关闭应用后重试。', mbError, MB_OK);
    end
    else if ResultCode <> 0 then
    begin
      Log('SmartBP transaction installer failed. ExitCode=' + IntToStr(ResultCode));
      SmartBpInstallExitCode := ResultCode;
      if not WizardSilent then
        MsgBox('SmartBP 模块未能安装。原有模块和离线修复材料已保留，请关闭应用后重试。', mbError, MB_OK);
    end
    else
      Log('SmartBP module installed through the shared transactional installer.');
    if SmartBpInstallExitCode = 0 then
      CleanupSmartBpInstallerStaging();
  end;
  if (CurStep = ssDone) and (SmartBpInstallExitCode <> 0) then
    WizardForm.FinishedLabel.Caption := 'SmartBP 模块安装失败。原有模块和离线修复材料已保留，请关闭应用后重试。';
end;

function GetCustomSetupExitCode(): Integer;
begin
  Result := SmartBpInstallExitCode;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  mres: integer;
  MutexHandle: LongWord;
begin
  case CurUninstallStep of
    usUninstall:
      begin
        mres := IDNO;
        if not UninstallSilent then
          mres := MsgBox(CustomMessage('UserDataCurrentAccount'), mbConfirmation, MB_YESNO or MB_DEFBUTTON2)
        else
          Log('Silent uninstall keeps user data by policy.');
        if not SmartBpAcquireModuleLifecycleMutex(MutexHandle) then
        begin
          Log('SmartBP module and user data were preserved because lifecycle ownership is unavailable.');
          exit;
        end;
        try
          DeleteSmartBpModuleOnUninstall(mres = IDYES);
          if mres = IDYES then
            SmartBpDeleteKnownCurrentAccountData();
        finally
          SmartBpReleaseModuleLifecycleMutex(MutexHandle);
        end;
      end;
  end;
end;

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\neo-bpsys-wpf\SmartBpModule"; Flags: uninsdeletekeyifempty
Root: HKCU; Subkey: "Software\Classes\.bpui"; ValueType: string; ValueName: ""; ValueData: "{#MyAppName}.bpui"; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Classes\{#MyAppName}.bpui"; ValueType: string; ValueName: ""; ValueData: "BP UI Layout Package"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\{#MyAppName}.bpui\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: "{app}\{#BpuiIconName}"
Root: HKCU; Subkey: "Software\Classes\{#MyAppName}.bpui\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: postinstall shellexec skipifdoesntexist skipifsilent
