; ToastFish Inno Setup 安装脚本
; 编译器: ISCC.exe (Inno Setup 6.7+)
; 运行: "ISCC.exe" toastfish.iss
; 说明: 本脚本内所有路径均为相对 .iss 所在目录（Installer\），克隆到任意位置都能编译。

#define MyAppName "ToastFish"
; ★ 版本号唯一来源（Single Source of Truth）—— 发版时只改这一行，
;   build-installer.ps1 会读取它推导安装包文件名，VersionInfoVersion 由它拼接。
;   同步项：Source\ToastFish-main\Properties\AssemblyInfo.cs 的 AssemblyVersion/AssemblyFileVersion
#define MyAppVersion "3.6.3"
#define MyAppVersion4 MyAppVersion + ".0"
#define MyAppPublisher "ToastFish"
#define MyAppExeName "ToastFish.exe"
; 打包暂存目录（由 build-installer.ps1 生成；相对 .iss 所在目录）
#define SourceRoot "staging"

[Setup]
AppId={{A1B2C3D4-E5F6-7890-ABCD-EF1234567890}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppCopyright=Copyright (C) 2026 ToastFish
VersionInfoVersion={#MyAppVersion4}
DefaultDirName={localappdata}\{#MyAppName}
DefaultGroupName={#MyAppName}
AllowNoIcons=yes
OutputDir=.
OutputBaseFilename=ToastFish-v{#MyAppVersion}-Setup
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=lowest
DisableWelcomePage=no
DisableProgramGroupPage=yes
; 不弹「这些程序正在使用需要更新的文件」（安装包自带 Python 运行时，
; 只要有 python.exe 在跑就会把「Python」列进去，而自动关闭经常失败 →
; 弹出「无法自动关闭所有应用程序」。我们自己按路径结束旧安装目录里的 python，
; 绝不碰用户自己的 Python，也绝不重启它。
CloseApplications=no
RestartApplications=no
; 相对路径即可——ISCC 基于 .iss 所在目录解析
InfoBeforeFile=安装说明.txt
UninstallDisplayName=ToastFish v{#MyAppVersion}
UninstallDisplayIcon={app}\{#MyAppExeName}
SetupIconFile=..\Source\ToastFish-main\chika64.ico

[Messages]
; ============ 窗口标题 ============
SetupWindowTitle=安装 - [name]
UninstallAppTitle=卸载
UninstallAppFullTitle=[name] 卸载

; ============ 对话框 ============
InformationTitle=信息
ConfirmTitle=确认
ErrorTitle=错误
ExitSetupTitle=退出安装
ExitSetupMessage=安装尚未完成。如果现在退出，程序将不会被安装。%n%n你可以稍后再运行安装程序完成安装。%n%n确定要退出吗？
AboutSetupMenuItem=关于安装程序(&A)...
AboutSetupTitle=关于安装程序
AboutSetupMessage=%1 版本 %2%n%3%n%n%1 主页:%n%4
ButtonBack=< 上一步(&B)
ButtonNext=下一步(&N) >
ButtonInstall=安装(&I)
ButtonOK=确定
ButtonCancel=取消
ButtonYes=是(&Y)
ButtonNo=否(&N)
ButtonFinish=完成(&F)
ButtonBrowse=浏览(&B)...
ButtonWizardBrowse=浏览(&R)...
ButtonNewFolder=新建文件夹(&M)
ClickNext=点击「下一步」继续，或点击「取消」退出安装。
BeveledLabel=

; ============ 1) 欢迎页 ============
WelcomeLabel1=欢迎使用 [name] 安装向导
WelcomeLabel2=[name] 是一个常驻系统托盘的背单词工具：按 Alt+Q 弹出单词，按 Alt+1~4 作答，不打断你正在做的事。%n%n接下来会先让你确认几项安装选项，然后复制文件，整个过程约 1 分钟。

; ============ 2) 信息页（安装手册） ============
WizardInfoBefore=安装说明
InfoBeforeLabel=下面这几行说清了它能干什么、装完怎么开始、遇到安全提示怎么办：
InfoBeforeClickLabel=我已阅读并理解上述安装说明(&R)

; ============ 3) 选择安装目录页 ============
WizardSelectDir=选择安装位置
SelectDirDesc=[name] 应该安装到哪里？
SelectDirLabel3=安装程序将把 [name] 安装到以下文件夹。
SelectDirBrowseLabel=点击「下一步」继续。如需选择其他文件夹，点击「浏览」。
BrowseDialogTitle=浏览文件夹
BrowseDialogLabel=从下面的列表中选择一个文件夹，然后点击「确定」。
NewFolderName=新建文件夹
DiskSpaceMBLabel=至少需要 [mb] MB 可用磁盘空间。
CannotInstallToNetworkDrive=无法安装到网络驱动器。
CannotInstallToUNCPath=无法安装到 UNC 路径。
InvalidPath=请输入完整路径（含盘符），例如：%n%nC:\APP%n%n或 UNC 路径：%n%n\\server\share
InvalidDrive=所选驱动器或 UNC 共享不存在或无法访问，请重新选择。
DiskSpaceWarningTitle=磁盘空间不足
DiskSpaceWarning=安装至少需要 %1 KB 可用空间，但所选驱动器仅剩 %2 KB。%n%n仍要继续吗？
DirNameTooLong=文件夹名称或路径过长。
InvalidDirName=文件夹名称无效。
DirExistsTitle=文件夹已存在
DirExists=文件夹%n%n%1%n%n已存在。是否仍安装到该文件夹？
DirDoesntExistTitle=文件夹不存在
DirDoesntExist=文件夹%n%n%1%n%n不存在。是否创建该文件夹？

; ============ 4) 选择组件页 ============
WizardSelectComponents=选择组件
SelectComponentsDesc=选择要安装的内容
SelectComponentsLabel2=「主程序」和「词库数据」是必需的 —— 没有词库就没有单词可背。日语五十音发音只有学日语时才需要，可以取消。%n%n选错了也没关系，以后重新运行安装包就能补上。
FullInstallation=标准安装
CompactInstallation=最小安装
CustomInstallation=自定义安装
ComponentsDiskSpaceMBLabel=当前选择至少需要 [mb] MB 磁盘空间。
ComponentSize1=%1 KB
ComponentSize2=%1 MB
NoUninstallWarningTitle=组件已存在
NoUninstallWarning=安装程序检测到以下组件已安装：%n%n%1%n%n取消勾选不会卸载它们。%n%n仍要继续吗？

; ============ 5) 选择任务页 ============
WizardSelectTasks=选择附加任务
SelectTasksDesc=几个可选的附加事项
SelectTasksLabel2=这些都是可选的，安装后也能随时更改。不确定就保持默认，直接点「下一步」。

; ============ 6) 准备安装页 ============
WizardReady=准备安装
ReadyLabel1=安装程序已就绪，即将安装 [name] 到你的计算机。
ReadyLabel2a=点击「安装」开始安装，或点击「上一步」检查或修改设置。
ReadyLabel2b=点击「安装」开始安装。
ReadyMemoUserInfo=用户信息:
ReadyMemoDir=安装目录:
ReadyMemoType=安装类型:
ReadyMemoComponents=选定组件:
ReadyMemoGroup=开始菜单文件夹:
ReadyMemoTasks=附加任务:

; ============ 7) 正在安装页 ============
WizardInstalling=正在安装
InstallingLabel=请稍候，安装程序正在安装 [name] 到你的计算机。

; ============ 8) 安装完成页 ============
FinishedHeadingLabel=[name] 安装完成
FinishedLabel=[name] 已经装好了。%n%n接下来：%n1. 程序不会弹出主窗口，而是缩到任务栏右下角的系统托盘（找不到就点任务栏的 ^ 展开）%n2. 按 Alt+Q 开始学习，按 Alt+1~4 选择记忆程度%n3. 右键点击托盘图标，可以使用全部功能%n%n第一次使用，建议先看「使用说明」。
FinishedLabelNoIcons=[name] 已经装好了。到「开始菜单 → ToastFish」启动它。%n%n程序会缩到任务栏右下角的系统托盘，按 Alt+Q 开始学习，按 Alt+1~4 作答。
ClickFinish=点击「完成」退出安装向导。
RunEntryExec=运行 %1
RunEntryShellExec=查看 %1
ShowReadmeCheck=是，我想查看自述文件
FinishedRestartLabel=为完成 [name] 的安装，需要重新启动计算机。是否立即重启？
FinishedRestartMessage=为完成 [name] 的安装，需要重新启动计算机。%n%n是否立即重启？
YesRadio=立即重启(&Y)
NoRadio=稍后手动重启(&N)

; ============ 安装进度状态 ============
StatusClosingApplications=正在关闭应用程序...
StatusCreateDirs=正在创建目录...
StatusExtractFiles=正在解压文件...
StatusCreateIcons=正在创建快捷方式...
StatusCreateIniEntries=正在创建配置...
StatusCreateRegistryEntries=正在写入注册表...
StatusRegisterFiles=正在注册文件...
StatusSavingUninstall=正在保存卸载信息...
StatusRunProgram=正在完成安装...
StatusRestartingApplications=正在重启应用程序...
StatusRollback=正在回滚更改...

; ============ 错误/提示 ============
SetupAppRunningError=安装程序检测到 %1 正在运行。%n%n请关闭所有实例后点击「确定」继续，或点击「取消」退出。
ErrorCreatingDir=安装程序无法创建目录 "%1"
ErrorInternal2=内部错误: %1
SetupAborted=安装未完成。%n%n请修复问题后重新运行安装程序。

; ============ 卸载界面 ============
ConfirmUninstall=确定要完全卸载 [name] 及其所有组件吗？
UninstallStatusLabel=请稍候，正在卸载 [name] ...
UninstalledAll=[name] 已成功从你的计算机中移除。
UninstalledMost=[name] 卸载完成。%n%n部分文件无法自动移除，可手动删除。
UninstalledAndNeedsRestart=为完成 [name] 的卸载，需要重新启动计算机。%n%n是否立即重启？
WizardUninstalling=卸载状态
StatusUninstalling=正在卸载 %1 ...

; ============ 卸载器错误 ============
UninstallNotFound=文件 "%1" 不存在，无法卸载。
UninstallOpenError=文件 "%1" 无法打开，无法卸载。
UninstallUnsupportedVer=卸载日志 "%1" 格式不被此版本卸载器支持。无法卸载。
UninstallDataCorrupted="%1" 文件已损坏，无法卸载。

[CustomMessages]
; 仅为 Inno Setup 不内置的消息键使用 CustomMessages

[Types]
Name: "full"; Description: "标准安装（推荐）"
Name: "compact"; Description: "最小安装（仅主程序，不含词库）"
Name: "custom"; Description: "自定义安装"; Flags: iscustom

[Components]
Name: "main"; Description: "主程序（必需）"; Types: full compact custom; Flags: fixed
Name: "db"; Description: "词库数据（约 22 MB：英语 16 套 + 日语；不装就没有单词可背）"; Types: full custom; ExtraDiskSpaceRequired: 23592960
Name: "audio"; Description: "日语五十音发音（104 个 MP3，只学英语可以取消勾选）"; Types: full; ExtraDiskSpaceRequired: 5406720

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "快捷方式："; Flags: checkedonce
Name: "launchafter"; Description: "安装完成后立即启动 ToastFish"; GroupDescription: "其他："
Name: "migratedata"; Description: "从旧版本导入学习进度（仅首次安装且目标无旧数据时可选，整库复制不合并）"; GroupDescription: "数据迁移："; Flags: unchecked

[Files]
; 主程序
Source: "{#SourceRoot}\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion; Components: main
Source: "{#SourceRoot}\*.config"; DestDir: "{app}"; Flags: ignoreversion; Components: main
Source: "{#SourceRoot}\*.manifest"; DestDir: "{app}"; Flags: ignoreversion; Components: main

; DLL 依赖
Source: "{#SourceRoot}\*.dll"; DestDir: "{app}"; Flags: ignoreversion; Components: main

; SQLite 原生互操作
Source: "{#SourceRoot}\x64\*"; DestDir: "{app}\x64"; Flags: ignoreversion; Components: main
Source: "{#SourceRoot}\x86\*"; DestDir: "{app}\x86"; Flags: ignoreversion; Components: main

; Resources - 数据库（重要：仅首次安装写入，永不卸载删除，保护用户学习数据）
Source: "{#SourceRoot}\Resources\inami.db"; DestDir: "{app}\Resources"; Flags: ignoreversion onlyifdoesntexist uninsneveruninstall; Components: db
Source: "{#SourceRoot}\Resources\mute.mp3"; DestDir: "{app}\Resources"; Flags: ignoreversion; Components: main
Source: "{#SourceRoot}\Resources\Star.pdf"; DestDir: "{app}\Resources"; Flags: ignoreversion; Components: main
Source: "{#SourceRoot}\Resources\使用说明.html"; DestDir: "{app}\Resources"; Flags: ignoreversion; Components: main
Source: "{#SourceRoot}\Resources\自定义模板.xlsx"; DestDir: "{app}\Resources"; Flags: ignoreversion; Components: main
Source: "{#SourceRoot}\Resources\Gif\*"; DestDir: "{app}\Resources\Gif"; Flags: ignoreversion; Components: main
Source: "{#SourceRoot}\Resources\Goin\*"; DestDir: "{app}\Resources\Goin"; Flags: ignoreversion; Components: audio
; 仪表盘（学习报告）依赖
Source: "{#SourceRoot}\Resources\vue.min.js"; DestDir: "{app}\Resources"; Flags: ignoreversion; Components: main
Source: "{#SourceRoot}\Resources\chart.min.js"; DestDir: "{app}\Resources"; Flags: ignoreversion; Components: main
Source: "{#SourceRoot}\Resources\dashboard.template.html"; DestDir: "{app}\Resources"; Flags: ignoreversion; Components: main
Source: "{#SourceRoot}\Resources\generate_dashboard.py"; DestDir: "{app}\Resources"; Flags: ignoreversion; Components: main
Source: "{#SourceRoot}\Resources\essay_api.py"; DestDir: "{app}\Resources"; Flags: ignoreversion; Components: main
; 内置 Python 运行时（issue #2：全新电脑没有 Python，仪表盘生成脚本无法执行）
Source: "{#SourceRoot}\Resources\python\*"; DestDir: "{app}\Resources\python"; Flags: ignoreversion recursesubdirs createallsubdirs; Components: main
; 仅供安装过程调用，不安装到 {app}
Source: "kill_python.ps1"; DestDir: "{tmp}"; Flags: dontcopy deleteafterinstall
; 停 ToastFish 的路径保护脚本：安装阶段仅从临时目录提取，不写入 {app}
Source: "kill_toastfish.ps1"; DestDir: "{tmp}"; Flags: dontcopy deleteafterinstall
; 卸载器不能使用 ExtractTemporaryFile；安装同一脚本供卸载阶段调用（普通文件默认随卸载删除）
Source: "kill_toastfish.ps1"; DestDir: "{app}"; Flags: ignoreversion; Components: main

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "立即启动 ToastFish"; Flags: nowait postinstall skipifsilent; Tasks: launchafter

[Code]
var
  IsFirstDbInstall: Boolean;
  MigrationPage: TInputFileWizardPage;

// 仅停止 ExecutablePath 精确等于 AppDir\ToastFish.exe 的进程。
// 返回保护脚本退出码：0=已无目标或全部停止；非0=路径无法核实/停止失败。绝不按映像名兜底。
function StopToastFishAt(AppDir, Script: String): Integer;
var
  ResultCode: Integer;
begin
  Result := -1;
  if (AppDir = '') or (Script = '') then
  begin
    Log('StopToastFishAt refused: empty AppDir or helper path');
    exit;
  end;
  if not FileExists(Script) then
  begin
    Log('StopToastFishAt refused: helper missing: ' + Script);
    exit;
  end;
  if not Exec('powershell.exe',
       '-NoProfile -ExecutionPolicy Bypass -File "' + Script + '" "' + AppDir + '"',
       '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
  begin
    Log('StopToastFishAt failed to launch helper: ' + Script);
    exit;
  end;
  Result := ResultCode;
  Log('StopToastFishAt: ' + AppDir + ' (exit ' + IntToStr(ResultCode) + ')');
end;
// 上一版登记过的安装目录（未安装过则为空串，去掉末尾反斜杠）
function PrevInstallDir: String;
var
  PrevDir: String;
begin
  Result := '';
  if RegQueryStringValue(HKCU,
       'Software\Microsoft\Windows\CurrentVersion\Uninstall\{A1B2C3D4-E5F6-7890-ABCD-EF1234567890}_is1',
       'InstallLocation', PrevDir) then
    Result := RemoveBackslashUnlessRoot(PrevDir);
end;

// 结束旧安装目录下 Resources\python\ 启动的 python 进程。
// 按可执行文件路径匹配，不会碰用户自己装的 Python（那是另一个目录）。
procedure KillBundledPython(AppDir: String);
var
  ResultCode: Integer;
  Script: String;
begin
  if AppDir = '' then
    exit;
  ExtractTemporaryFile('kill_python.ps1');
  Script := ExpandConstant('{tmp}\kill_python.ps1');
  Exec('powershell.exe',
       '-NoProfile -ExecutionPolicy Bypass -File "' + Script + '" "' + AppDir + '"',
       '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Log('KillBundledPython: ' + AppDir + ' (exit ' + IntToStr(ResultCode) + ')');
end;
function InitializeUninstall: Boolean;
var
  AppDir: String;
  GuardCode: Integer;
begin
  Result := True;
  AppDir := RemoveBackslashUnlessRoot(ExpandConstant('{app}'));
  // 卸载器不能 ExtractTemporaryFile，使用安装到 {app} 的同一脚本（普通文件默认随卸载删除）。
  GuardCode := StopToastFishAt(AppDir, AppDir + '\kill_toastfish.ps1');
  if GuardCode <> 0 then
  begin
    Result := False;
    Log('InitializeUninstall aborted: path guard exit ' + IntToStr(GuardCode) + '; no name-based fallback');
    MsgBox('无法确认并安全停止当前安装目录中的 ToastFish（保护脚本退出码 ' + IntToStr(GuardCode) + '）。卸载已中止，未按进程名强杀，也未删除文件。请先手动关闭该程序，或核实该目录权限后重试。', mbError, MB_OK);
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  AppDir, GuardScript: String;
  GuardCode: Integer;
begin
  Result := '';
  AppDir := RemoveBackslashUnlessRoot(ExpandConstant('{app}'));
  // 此时 {app} 才是本次实际目标目录；先校验并仅停该目录的 ToastFish.exe。
  ExtractTemporaryFile('kill_toastfish.ps1');
  GuardScript := ExpandConstant('{tmp}\kill_toastfish.ps1');
  GuardCode := StopToastFishAt(AppDir, GuardScript);
  if GuardCode <> 0 then
  begin
    Log('PrepareToInstall aborted: ToastFish path guard exit ' + IntToStr(GuardCode));
    Result := '无法确认并停止当前安装目录中的 ToastFish（保护脚本退出码 ' + IntToStr(GuardCode) + '）。安装已中止，未按进程名强杀，也未继续写入文件。请关闭该程序后重试。';
    Exit;
  end;
  KillBundledPython(AppDir);
  KillBundledPython(PrevInstallDir);
end;

// 自动搜索可选的旧数据库文件位置，减少在迁移页手动填写路径
// 顺序：注册表里的旧安装目录 → 安装包同级仓库目录 → 默认安装目录
function AutoDetectOldDb: String;
var
  RepoPath, InstalledPath, PrevDir, PrevDb: String;
begin
  Result := '';
  // 1) 上一版（任何 Inno Setup 版本）登记过的安装目录 —— 最可靠，
  //    用户改过安装位置、或者旧版不在 %LOCALAPPDATA% 时也能找到
  PrevDir := PrevInstallDir;
  if PrevDir <> '' then
  begin
    PrevDb := PrevDir + '\Resources\inami.db';
    if FileExists(PrevDb) then
      Result := PrevDb;
  end;

  // 2) 开发机：安装包若位于仓库的 Installer\ 目录下，旧库在同级 ToastFish\Resources\
  if Result = '' then
  begin
    RepoPath := ExpandConstant('{src}\..\ToastFish\Resources\inami.db');
    if FileExists(RepoPath) then
      Result := RepoPath;
  end;

  // 3) 默认安装位置：%LOCALAPPDATA%\ToastFish\Resources\inami.db
  if Result = '' then
  begin
    InstalledPath := ExpandConstant('{localappdata}\ToastFish\Resources\inami.db');
    if FileExists(InstalledPath) then
      Result := InstalledPath;
  end;

  Log('AutoDetectOldDb = ' + Result);
end;

// 在"选择附加任务"页之后创建数据迁移文件选择页
procedure InitializeWizard;
var
  DetectedPath: String;
begin
  DetectedPath := AutoDetectOldDb;

  MigrationPage := CreateInputFilePage(
    wpSelectTasks,
    '整库导入旧版学习进度',
    '仅首次安装且目标无旧数据、没有需要保留的学习记录时适用；这是整库复制，不是合并。',
    '请选择旧版 ToastFish 的 Resources 文件夹中的 inami.db；不导入请留空并点击"下一步"。' + #13#10#13#10 +
    '提示：数据库文件名为 inami.db，位于旧版 ToastFish 的 Resources 文件夹中。');

  MigrationPage.Add('数据库文件:', 'SQLite 数据库 (*.db)|*.db|所有文件|*.*', '.db');

  if DetectedPath <> '' then
    MigrationPage.Values[0] := DetectedPath;
end;

// 仅勾选了"导入旧数据"时才显示迁移页面
function ShouldSkipPage(PageID: Integer): Boolean;
begin
  if PageID = MigrationPage.ID then
    Result := not WizardIsTaskSelected('migratedata')
  else
    Result := False;
end;

// ssInstall 阶段 {app} 已可用，在此记录是否有旧安装
procedure CurStepChanged(CurStep: TSetupStep);
var
  OldDbPath, NewDbPath: String;
  Migrated: Boolean;
begin
  if CurStep = ssInstall then
  begin
    KillBundledPython(ExpandConstant('{app}'));
    IsFirstDbInstall := not FileExists(ExpandConstant('{app}\Resources\inami.db'));
  end;

  if CurStep = ssPostInstall then
  begin
    // 覆盖安装：旧库已在原位，学习数据本来就保留着，无需（也不该）再复制
    if not IsFirstDbInstall then
    begin
      Log('Migration skipped: existing db found at ' + ExpandConstant('{app}\Resources\inami.db'));
      if WizardIsTaskSelected('migratedata') and (Trim(MigrationPage.Values[0]) <> '') then
        MsgBox('检测到这台电脑上已经装有 ToastFish 的数据库。' + #13#10#13#10 +
               '学习进度、SM2+ 参数和统计记录会原样保留，本次无需导入，已自动跳过。' + #13#10#13#10 +
               '你选的文件未做任何改动：' + #13#10 + MigrationPage.Values[0],
               mbInformation, MB_OK);
      Exit;
    end;

    // 用户未勾选迁移任务 → 使用空白数据库
    if not WizardIsTaskSelected('migratedata') then
    begin
      Log('Migration skipped: task not selected');
      Exit;
    end;

    OldDbPath := Trim(MigrationPage.Values[0]);
    if OldDbPath = '' then
    begin
      Log('Migration skipped: empty source path');
      Exit;
    end;

    NewDbPath := ExpandConstant('{app}\Resources\inami.db');

    // 验证用户选择的文件
    if not FileExists(OldDbPath) then
    begin
      Log('Migration failed: source not found ' + OldDbPath);
      MsgBox('未找到指定的数据库文件：' + #13#10 + OldDbPath + #13#10#13#10 +
             '将使用空白数据库开始。', mbInformation, MB_OK);
      Exit;
    end;

    // 源和目标是同一个文件（旧版本就装在这个目录）→ 什么都不用做
    if CompareText(OldDbPath, NewDbPath) = 0 then
    begin
      Log('Migration skipped: source equals destination');
      MsgBox('学习数据就在当前安装目录中，已经是最新的，无需导入。', mbInformation, MB_OK);
      Exit;
    end;

    // 执行迁移（先清掉可能残留的 WAL 影子文件，再连 db + -wal/-shm 一起复制）
    DeleteFile(NewDbPath + '-wal');
    DeleteFile(NewDbPath + '-shm');
    Migrated := CopyFile(OldDbPath, NewDbPath, False);
    if Migrated then
    begin
      if FileExists(OldDbPath + '-wal') then
        CopyFile(OldDbPath + '-wal', NewDbPath + '-wal', False);
      if FileExists(OldDbPath + '-shm') then
        CopyFile(OldDbPath + '-shm', NewDbPath + '-shm', False);
      Log('Migration OK: ' + OldDbPath + ' -> ' + NewDbPath);
      MsgBox('学习数据导入成功！' + #13#10#13#10 +
             '位置：' + NewDbPath + #13#10 +
             '学习进度、SM2+ 参数和统计记录已全部保留。',
             mbInformation, MB_OK);
    end
    else
    begin
      Log('Migration failed: CopyFile returned false, src=' + OldDbPath);
      MsgBox('导入失败：无法复制数据库文件。' + #13#10#13#10 +
             '文件：' + OldDbPath + #13#10 +
             '目标：' + NewDbPath + #13#10#13#10 +
             '可能原因：旧版 ToastFish 还在运行（数据库被占用）、' +
             '磁盘空间不足、或没有读取该文件的权限。' + #13#10 +
             '可以先用「以管理员身份运行」或把 inami.db 复制到桌面后再试。' + #13#10 +
             '本次将使用空白数据库开始。',
             mbError, MB_OK);
    end;
  end;
end;
