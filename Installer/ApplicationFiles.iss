; 两种安装器共用发布清单。只替换宿主随包发布的目录，不枚举目标机上的插件。
#define AppSource "..\build\neo-bpsys-wpf\"
#define PluginList AppSource + "BuiltinPlugins.txt"

[InstallDelete]
; 已撤下或并入宿主的历史内置插件。
Type: filesandordirs; Name: "{app}\Plugins\top.plfjy.bpsys.WebRenderer"
Type: filesandordirs; Name: "{app}\Plugins\top.plfjy.bpsys.Spout2WindowBridge"

[Files]
Source: "{#AppSource}{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion
; 插件单独复制。排除未启用的 3D 产物和由 SmartBP 管理的 CUDA 依赖与缓存。
Source: "{#AppSource}*"; DestDir: "{app}"; Excludes: "\Plugins,\BuiltinPlugins.txt,\Scene3DHost,\Resources\Scene3D,Runtime\Paddle\cuda,Runtime\Paddle\Dependencies,Runtime\Paddle\Downloads,PaddleRuntimeDownload"; Flags: ignoreversion recursesubdirs createallsubdirs

#define Folder
#define CharIndex
#sub CheckPluginCharacter
  #if !Pos(Copy(Folder, CharIndex, 1), "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789._-")
    #error Invalid character in built-in plugin directory
  #endif
#endsub

#sub InstallBuiltinPlugin
  #expr Folder = Trim(FileRead(ListHandle))
  #if Folder == "" || Pos("..", Folder) || Copy(Folder, 1, 1) == "."
    #error Invalid built-in plugin directory
  #endif
  #for {CharIndex = 1; CharIndex <= Len(Folder); CharIndex++} CheckPluginCharacter
  #if !FileExists(AppSource + "Plugins\" + Folder + "\manifest.yml")
    #error Missing built-in plugin manifest
  #endif
[InstallDelete]
Type: filesandordirs; Name: "{app}\Plugins\{#Folder}"
[Files]
Source: "{#AppSource}Plugins\{#Folder}\*"; DestDir: "{app}\Plugins\{#Folder}"; Flags: ignoreversion recursesubdirs createallsubdirs
#endsub

#define ListHandle FileOpen(PluginList)
#if !ListHandle || FileEof(ListHandle)
  #error Missing or empty BuiltinPlugins.txt. Publish the application before packaging.
#endif
#define PluginIndex
#for {PluginIndex = 0; !FileEof(ListHandle); PluginIndex++} InstallBuiltinPlugin
#expr FileClose(ListHandle)
