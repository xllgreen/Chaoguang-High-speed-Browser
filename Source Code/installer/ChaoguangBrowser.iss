; ============================================================================
;  晁光高速浏览器 (Chaoguang High-speed Browser) · Inno Setup 安装包脚本
;  源目录: ..\bin\Publish\ChaoguangBrowser-win-x64  (dotnet publish 自包含产物)
;  产物:   ..\bin\InstallerOutput\ChaoguangBrowser-Setup-<Version>.exe
;
;  重新出包: 先在 VS2026 / 命令行发布 Release，再双击 build-installer.bat
;  注意: AppId 是安装包的唯一标识，发布后升级/卸载都靠它，切勿随意更改。
;
;  语言说明: Inno Setup 6 官方安装包默认只随附英语 Default.isl；为保证开箱即
;  可编译、不依赖额外下载 ChineseSimplified.isl，这里向导基底使用 Default.isl
;  (底部按钮为英文)，而所有产品自有文字均为中文。若以后安装了简体中文语言包，
;  可在 [Languages] 增加 ChineseSimplified.isl 并把 Tasks/Run 文本改回 {cm:}。
; ============================================================================

[Setup]
AppId={{79BFA3F5-17D4-4F85-8519-E69717123DB8}
AppName=晁光高速浏览器
AppVersion=1.0.0
AppVerName=晁光高速浏览器 1.0.0
AppPublisher=XLL小绿绿
AppPublisherURL=https://github.com/xllgreen/Chaoguang-High-speed-Browser
AppSupportURL=https://github.com/xllgreen/Chaoguang-High-speed-Browser/issues
AppUpdatesURL=https://github.com/xllgreen/Chaoguang-High-speed-Browser/releases
DefaultDirName={autopf}\ChaoguangHighSpeedBrowser
DefaultGroupName=晁光高速浏览器
DisableProgramGroupPage=yes
OutputDir=..\bin\InstallerOutput
OutputBaseFilename=ChaoguangBrowser-Setup-1.0.0
Compression=lzma2/max
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
WizardStyle=modern
ShowLanguageDialog=no
UninstallDisplayIcon={app}\Edge18.Desktop.exe
UninstallDisplayName=晁光高速浏览器

[Languages]
Name: "default"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式(&D)"; GroupDescription: "附加选项："; Flags: checkedonce

[Files]
Source: "..\bin\Publish\ChaoguangBrowser-win-x64\*"; Excludes: "*.pdb"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\晁光高速浏览器"; Filename: "{app}\Edge18.Desktop.exe"
Name: "{group}\卸载晁光高速浏览器"; Filename: "{uninstallexe}"
Name: "{autodesktop}\晁光高速浏览器"; Filename: "{app}\Edge18.Desktop.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\Edge18.Desktop.exe"; Description: "立即启动晁光高速浏览器"; Flags: nowait postinstall skipifsilent
