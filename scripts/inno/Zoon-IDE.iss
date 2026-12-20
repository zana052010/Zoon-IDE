; Zoon IDE - Inno Setup 6 Installer Script
; Downloads portable compilers (Zig CC/C++ and Bun Web) during installation so users
; do not need to install toolchains manually. C# (Embedded Roslyn) is built into Zoon IDE.

#ifndef MyAppVersion
  #define MyAppVersion "0.1.0"
#endif

#ifndef PublishDir
  #define PublishDir "..\..\artifacts\release\win-x64-dir"
#endif

#ifndef OutputDir
  #define OutputDir "..\..\artifacts\release"
#endif

#define MyAppName "Zoon IDE"
#define MyAppPublisher "Zoon IDE"
#define MyAppURL "https://github.com/zana052010/Zoon-IDE"
#define MyAppExeName "Zoon.App.exe"
#define ZigVersion "0.14.0"
#define ZigDownloadUrl "https://ziglang.org/download/0.14.0/zig-windows-x86_64-0.14.0.zip"
#define BunDownloadUrl "https://github.com/oven-sh/bun/releases/latest/download/bun-windows-x64.zip"

[Setup]
AppId={{8F6E6E2E-7C5A-4A5B-9A2B-1E4C3D5F6A7B}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/issues
AppUpdatesURL={#MyAppURL}/releases
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
AllowNoIcons=yes
LicenseFile=
OutputDir={#OutputDir}
OutputBaseFilename=Zoon-IDE-Setup-win-x64
SetupIconFile=..\..\src\Zoon.App\Assets\zoon-ide.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2/normal
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64
ArchitecturesInstallIn64BitMode=x64
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
DisableProgramGroupPage=auto
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
russian.CompCore=Zoon IDE (основное приложение + встроенный компилятор C# Roslyn)
russian.CompCompilers=Портативные компиляторы (скачиваются автоматически при установке)
russian.CompZig=C / C++ компилятор: Zig CC {#ZigVersion} (~78 МБ, Portable Clang)
russian.CompBun=Web / TypeScript компилятор: Bun (~40 МБ, Portable)
russian.ExtractingCompiler=Распаковка компилятора %1...
russian.DownloadFailedTitle=Ошибка загрузки компиляторов
russian.DownloadFailedBody=Не удалось скачать один или несколько компиляторов:%n%n%1%n%nПродолжить установку Zoon IDE без них? (Компиляторы можно будет доустановить позже из самой IDE.)
russian.ExtractFailedBody=Не удалось распаковать %1 (код %2). Вы можете доустановить его позже из IDE.

english.CompCore=Zoon IDE (Core Application + Embedded C# Roslyn Compiler)
english.CompCompilers=Portable Compilers (downloaded automatically during setup)
english.CompZig=C / C++ Compiler: Zig CC {#ZigVersion} (~78 MB, Portable Clang)
english.CompBun=Web / TypeScript Compiler: Bun (~40 MB, Portable)
english.ExtractingCompiler=Extracting compiler %1...
english.DownloadFailedTitle=Compiler Download Error
english.DownloadFailedBody=Failed to download one or more compilers:%n%n%1%n%nContinue installing Zoon IDE without them? (You can install them later from inside the IDE.)
english.ExtractFailedBody=Failed to extract %1 (exit code %2). You can install it later from inside the IDE.

[Types]
Name: "full"; Description: "Full installation (IDE + C/C++ + Web compilers)"
Name: "compact"; Description: "Minimal installation (IDE + embedded C# Roslyn only)"
Name: "custom"; Description: "Custom installation"; Flags: iscustom

[Components]
Name: "core"; Description: "{cm:CompCore}"; Types: full compact custom; Flags: fixed
Name: "compilers"; Description: "{cm:CompCompilers}"; Types: full
Name: "compilers\zig"; Description: "{cm:CompZig}"; Types: full
Name: "compilers\bun"; Description: "{cm:CompBun}"; Types: full

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "extract-compiler.ps1"; Flags: dontcopy

[Dirs]
Name: "{app}\toolchains\win-x64"

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\{#MyAppExeName}"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
Type: filesandordirs; Name: "{app}\toolchains"

[Code]
var
  DownloadPage: TDownloadWizardPage;
  ZigZipPath: string;
  BunZipPath: string;
  WantZig: Boolean;
  WantBun: Boolean;

function OnDownloadProgress(const Url, FileName: String; const Progress, ProgressMax: Int64): Boolean;
begin
  Result := True;
end;

procedure InitializeWizard;
begin
  DownloadPage := CreateDownloadPage(SetupMessage(msgWizardPreparing), SetupMessage(msgPreparingDesc), @OnDownloadProgress);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  ErrMsg: string;
begin
  Result := True;

  if CurPageID = wpReady then
  begin
    WantZig := WizardIsComponentSelected('compilers\zig');
    WantBun := WizardIsComponentSelected('compilers\bun');

    ZigZipPath := ExpandConstant('{tmp}\zig-windows-x86_64-{#ZigVersion}.zip');
    BunZipPath := ExpandConstant('{tmp}\bun-windows-x64.zip');

    if not WantZig and not WantBun then
      Exit;

    DownloadPage.Clear;
    if WantZig then
      DownloadPage.Add('{#ZigDownloadUrl}', 'zig-windows-x86_64-{#ZigVersion}.zip', '');
    if WantBun then
      DownloadPage.Add('{#BunDownloadUrl}', 'bun-windows-x64.zip', '');

    DownloadPage.Show;
    try
      try
        DownloadPage.Download;
      except
        if DownloadPage.AbortedByUser then
        begin
          Result := False;
        end
        else
        begin
          ErrMsg := GetExceptionMessage;
          if MsgBox(FmtMessage(CustomMessage('DownloadFailedBody'), [ErrMsg]), mbConfirmation, MB_YESNO) = IDYES then
          begin
            if not FileExists(ZigZipPath) then
              WantZig := False;
            if not FileExists(BunZipPath) then
              WantBun := False;
            Result := True;
          end
          else
          begin
            Result := False;
          end;
        end;
      end;
    finally
      DownloadPage.Hide;
    end;
  end;
end;

procedure ExtractCompilerArchive(const DisplayName, ZipPath, SubFolder, ExeName: string);
var
  ScriptPath, TargetDir, Params: string;
  ResultCode: Integer;
begin
  if not FileExists(ZipPath) then
    Exit;

  WizardForm.StatusLabel.Caption := FmtMessage(CustomMessage('ExtractingCompiler'), [DisplayName]);

  ExtractTemporaryFile('extract-compiler.ps1');
  ScriptPath := ExpandConstant('{tmp}\extract-compiler.ps1');
  TargetDir := ExpandConstant('{app}\toolchains\win-x64\' + SubFolder);
  ForceDirectories(TargetDir);

  Params :=
    '-NoProfile -ExecutionPolicy Bypass -File "' + ScriptPath +
    '" -ZipPath "' + ZipPath +
    '" -TargetDir "' + TargetDir +
    '" -ExeName "' + ExeName + '"';

  if not Exec('powershell.exe', Params, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) or (ResultCode <> 0) then
  begin
    MsgBox(FmtMessage(CustomMessage('ExtractFailedBody'), [DisplayName, IntToStr(ResultCode)]), mbError, MB_OK);
  end;

  DeleteFile(ZipPath);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    if WantZig then
      ExtractCompilerArchive('Zig CC/C++ {#ZigVersion}', ZigZipPath, 'zig', 'zig.exe');
    if WantBun then
      ExtractCompilerArchive('Bun Web/TS', BunZipPath, 'bun', 'bun.exe');
  end;
end;
