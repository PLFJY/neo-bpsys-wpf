;汉化:MonKeyDu 
;由 Inno Setup 脚本向导 生成的脚本,有关创建 INNO SETUP 脚本文件的详细信息，请参阅文档！!

#include "SmartBpManagedAssetDefines.generated.issinc"

#define MyAppName "neo-bpsys-wpf"
; Extract File Version from EXE
#define AppExePath "..\build\neo-bpsys-wpf\neo-bpsys-wpf.exe"
#define MyAppVersion GetVersionNumbersString(AppExePath)
#define AppProductTextVersion GetStringFileInfo(AppExePath, "ProductVersion")
#define MyAppPublisher "PLFJY"
#define MyAppURL "https://bpsys.plfjy.top/"
#define MyAppExeName "neo-bpsys-wpf.exe"
#define BpuiIconName "bpui_icon.ico"

[Setup]
;注意:AppId 的值唯一标识此应用程序。请勿在安装程序中对其他应用程序使用相同的 AppId 值。
;（若要生成新的 GUID，请单击“工具”|”在 IDE 中生成 GUID）。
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
;下行注释，指定安装程序无法运行，除 Arm 上的 x64 和 Windows 11 之外的任何平台上.
ArchitecturesAllowed=x64compatible
WizardImageFile=侧图186x356.bmp
;WizardSmallImageFile=顶图165x54.bmp
WizardSmallImageFile=顶图54x54.bmp
;下行注释，强制安装程序在 64 位系统上，但不强制以 64 位模式运行.
ArchitecturesInstallIn64BitMode=x64compatible
DisableProgramGroupPage=yes
;下面两行注释是License文件和InfoShown
LicenseFile=License.txt
;InfoBeforeFile=Readme.txt
;取消下行前面 ; 符号，在非管理安装模式下运行（仅为当前用户安装）.
;PrivilegesRequired=lowest
OutputDir=..\build\
OutputBaseFilename=neo-bpsys-wpf_Installer
SetupIconFile=..\neo-bpsys-wpf\favicon.ico
SolidCompression=yes
WizardStyle=modern

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
chinesesimplified.UserDataCurrentAccount=是否删除当前 Windows 账户的用户数据？(包括日志、自定义 UI、设置、插件、SmartBP OCR 模型和 Runtime)
english.UserDataCurrentAccount=Delete this Windows account's user data? (including logs, custom UI, settings, plugins, SmartBP OCR models and runtimes)

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: checkablealone

[Files]
Source: "..\build\neo-bpsys-wpf\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion
; CUDA 依赖和下载缓存归模块管理，即使发布目录误带这些目录也不得通过软件更新覆盖。
Source: "..\build\neo-bpsys-wpf\*"; DestDir: "{app}"; Excludes: "{#SmartBpManagedAssetExcludes}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion

; Dependency installer is included; InitializeSetup skips it only under Wine.
#include "InnoDependencyInstaller\CodeDependencies.iss"

[Code]

function IsWine: Boolean;
begin
  Result := RegKeyExists(HKCU, 'Software\Wine') or RegKeyExists(HKLM, 'Software\Wine');
end;

procedure InitializeWizard();
begin
  Log('InitializeWizard: begin.');

  if WizardSilent or IsWine then
  begin
    Log('Wine or silent mode detected: skipping license radio pre-check.');
  end
  else
  begin
    WizardForm.LICENSEACCEPTEDRADIO.checked := true;
  end;

  Log('InitializeWizard: end.');
end;

function InitializeSetup: Boolean;
begin
  if IsWine then
    Log('Wine environment detected: skipping dependency installation.')
  else begin
    Dependency_AddDotNet100Desktop;
    Log('Dependency installation enabled (.NET Desktop Runtime 10.0).');
  end;
  Result := True;
end;

function IsSameOrChildPath(Child: string; Parent: string): Boolean;
var
  NormalChild, NormalParent: string;
begin
  NormalChild := Lowercase(AddBackslash(RemoveBackslash(Child)));
  NormalParent := Lowercase(AddBackslash(RemoveBackslash(Parent)));
  Result := (NormalParent <> '\') and (Pos(NormalParent, NormalChild) = 1);
end;

function SmartBpIsUnsafeModulePath(Value, AppDir: string): Boolean; forward;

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
    Log('Ignored SmartBP registry path because no matching state file exists for this uninstall account: ' + RegistryRoot);

  RegDeleteValue(HKCU, 'Software\neo-bpsys-wpf\SmartBpModule', 'ModuleRoot');
end;

//卸载时仅在状态文件与所有权清单证明目录可安全删除后移除 SmartBP 模块；用户数据仍由用户选择是否删除
procedure CurUninstallStepChanged (CurUninstallStep: TUninstallStep);
var
    mres : integer;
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
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: postinstall shellexec skipifdoesntexist
