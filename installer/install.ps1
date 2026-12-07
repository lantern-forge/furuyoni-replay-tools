# Furuyoni 录像工具 一键安装 / 更新 / 卸载
# 由同目录上一级的 「安装或更新.bat」 / 「卸载.bat」 调用；也可以手动运行：
#   powershell -ExecutionPolicy Bypass -File install.ps1 [-GameDir "<游戏目录>"] [-Uninstall] [-Yes]
param(
    [string]$GameDir = "",
    [switch]$Uninstall,
    [switch]$Yes,                 # 不询问，全部用默认选项（测试用）
    [switch]$ForceInterop,        # 即使游戏没更新也重新生成互操作 DLL
    [string]$UnityLibsZip = ""    # 用本地的 Unity 基础库 zip，不联网下载
)
$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
$Here = $PSScriptRoot
$AppId = 3446770
$GameExe = "furuyoni_digital.exe"
$PluginName = "FuruyoniReplayCapture"

function Say($msg, $color = "Gray") { Write-Host $msg -ForegroundColor $color }
function Step($msg) { Write-Host ""; Write-Host "== $msg" -ForegroundColor Cyan }
function Ok($msg) { Write-Host "   $msg" -ForegroundColor Green }
function Ask($question, $default = $true) {
    if ($Yes) { return $default }
    $hint = if ($default) { "[Y/n]" } else { "[y/N]" }
    $a = Read-Host "$question $hint"
    if ([string]::IsNullOrWhiteSpace($a)) { return $default }
    return $a.Trim().ToLower().StartsWith("y")
}
function Pause-Exit($code) {
    if (-not $Yes) { Write-Host ""; Read-Host "按回车键关闭窗口" | Out-Null }
    exit $code
}

function Run-Native($exe, [string[]]$argList, $log) {
    # PowerShell 5.1 在 Stop 模式下会把原生程序的 stderr 当成异常，这里临时放宽
    $old = $ErrorActionPreference; $ErrorActionPreference = "Continue"
    try { & $exe @argList *> $log } finally { $ErrorActionPreference = $old }
    return $LASTEXITCODE
}

# ---------------------------------------------------------------- 找游戏目录
function Test-Game($dir) { return $dir -and (Test-Path (Join-Path $dir $GameExe)) -and (Test-Path (Join-Path $dir "GameAssembly.dll")) }

function Find-Game {
    if ($GameDir) {
        if (Test-Game $GameDir) { return (Resolve-Path $GameDir).Path }
        throw "指定的目录里没有找到 $GameExe ：$GameDir"
    }
    # 1) 安装包解压在游戏目录里（或就是游戏目录）
    $p = $Here
    for ($i = 0; $i -lt 3 -and $p; $i++) {
        if (Test-Game $p) { return $p }
        $p = Split-Path $p -Parent
    }
    # 2) 从 Steam 的库文件夹里找
    $libs = @()
    foreach ($key in "HKCU:\Software\Valve\Steam", "HKLM:\SOFTWARE\WOW6432Node\Valve\Steam", "HKLM:\SOFTWARE\Valve\Steam") {
        try {
            $item = Get-ItemProperty $key -ErrorAction Stop
            foreach ($v in $item.SteamPath, $item.InstallPath) { if ($v) { $libs += ($v -replace "/", "\") } }
        } catch { }
    }
    foreach ($steam in @($libs)) {
        $vdf = Join-Path $steam "steamapps\libraryfolders.vdf"
        if (Test-Path $vdf) {
            foreach ($m in [regex]::Matches((Get-Content $vdf -Raw -Encoding UTF8), '"path"\s+"([^"]+)"')) {
                $libs += ($m.Groups[1].Value -replace "\\\\", "\")
            }
        }
    }
    foreach ($lib in ($libs | Select-Object -Unique)) {
        $folder = "Furuyoni Digital"
        $acf = Join-Path $lib "steamapps\appmanifest_$AppId.acf"
        if (Test-Path $acf) {
            $m = [regex]::Match((Get-Content $acf -Raw -Encoding UTF8), '"installdir"\s+"([^"]+)"')
            if ($m.Success) { $folder = $m.Groups[1].Value }
        }
        $dir = Join-Path $lib "steamapps\common\$folder"
        if (Test-Game $dir) { return $dir }
    }
    # 3) 让用户自己选
    if ($Yes) { throw "没有找到游戏目录，请用 -GameDir 指定。" }
    Say "没有自动找到游戏目录，请在弹出的窗口里选择游戏文件夹（里面有 $GameExe）。" Yellow
    Add-Type -AssemblyName System.Windows.Forms
    $dlg = New-Object System.Windows.Forms.FolderBrowserDialog
    $dlg.Description = "选择 Furuyoni Digital 的游戏文件夹（里面有 $GameExe）"
    if ($dlg.ShowDialog() -eq "OK" -and (Test-Game $dlg.SelectedPath)) { return $dlg.SelectedPath }
    throw "选择的文件夹里没有 $GameExe 。可以在 Steam 里右键游戏 → 管理 → 浏览本地文件 找到游戏文件夹。"
}

function Wait-GameClosed($game) {
    while ($true) {
        $p = Get-Process ($GameExe -replace "\.exe$", "") -ErrorAction SilentlyContinue |
            Where-Object { $_.WorkingSet64 -gt 50MB -and (-not $_.Path -or $_.Path -like "$game\*") }
        if (-not $p) { return }
        if ($Yes) { throw "游戏正在运行，请先关闭游戏。" }
        Say "游戏正在运行，请先关闭游戏，然后按回车继续。" Yellow
        Read-Host | Out-Null
    }
}

# ---------------------------------------------------------------- 安装步骤
function Install-BepInEx($game) {
    Step "1/5 安装 BepInEx（mod 加载器）"
    $src = Join-Path $Here "BepInEx-pkg"
    $core = Join-Path $game "BepInEx\core\BepInEx.Unity.IL2CPP.dll"
    $same = (Test-Path $core) -and ((Get-Item $core).Length -eq (Get-Item (Join-Path $src "BepInEx\core\BepInEx.Unity.IL2CPP.dll")).Length)
    Copy-Item (Join-Path $src "*") $game -Recurse -Force
    if ($same) { Ok "已是同一版本（已重新覆盖一次核心文件）" } else { Ok "已安装 BepInEx 6.0.0-be.793" }

    $cfgDir = Join-Path $game "BepInEx\config"
    New-Item -ItemType Directory -Force $cfgDir | Out-Null
    $cfg = Join-Path $cfgDir "BepInEx.cfg"
    if (Test-Path $cfg) {
        $text = Get-Content $cfg -Raw -Encoding UTF8
        if ($text -match '(?m)^\s*UpdateInteropAssemblies\s*=') {
            $text = [regex]::Replace($text, '(?m)^([ \t]*UpdateInteropAssemblies[ \t]*=[ \t]*)[^\r\n]*', '${1}false')
        } elseif ($text -match '(?m)^\[IL2CPP\]') {
            $text = [regex]::Replace($text, '(?m)^\[IL2CPP\]\s*$', "[IL2CPP]`r`n`r`nUpdateInteropAssemblies = false", 1)
        } else {
            $text += "`r`n[IL2CPP]`r`n`r`nUpdateInteropAssemblies = false`r`n"
        }
        [IO.File]::WriteAllText($cfg, $text, (New-Object Text.UTF8Encoding($false)))
    } else {
        [IO.File]::WriteAllText($cfg, "[IL2CPP]`r`n`r`n## BepInEx 自带的 Cpp2IL 在本游戏上会失败，互操作 DLL 由安装器生成`r`nUpdateInteropAssemblies = false`r`n", (New-Object Text.UTF8Encoding($false)))
    }
    Ok "已设置 UpdateInteropAssemblies = false"
}

function Install-UnityLibs($game) {
    Step "2/5 准备 Unity 基础库"
    $dir = Join-Path $game "BepInEx\unity-libs"
    if (Test-Path (Join-Path $dir "UnityEngine.CoreModule.dll")) { Ok "已存在，跳过"; return }
    $fv = (Get-Item (Join-Path $game "UnityPlayer.dll")).VersionInfo.FileVersion
    $ver = ($fv -split "\.")[0..2] -join "."
    New-Item -ItemType Directory -Force $dir | Out-Null
    $zip = $UnityLibsZip
    if (-not $zip) {
        $zip = Join-Path $env:TEMP "furuyoni_unity_$ver.zip"
        $url = "https://unity.bepinex.dev/libraries/$ver.zip"
        Say "   下载 $url"
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        $ok = $false
        for ($i = 1; $i -le 3 -and -not $ok; $i++) {
            try { Invoke-WebRequest $url -OutFile $zip -UseBasicParsing -TimeoutSec 120; $ok = $true }
            catch { Say "   第 $i 次下载失败：$($_.Exception.Message)" Yellow; Start-Sleep 2 }
        }
        if (-not $ok) {
            throw "Unity 基础库下载失败。可以用浏览器下载 $url ，放到 $dir 里解压，然后重新运行安装。"
        }
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $z = [IO.Compression.ZipFile]::OpenRead($zip)
    try {
        foreach ($e in $z.Entries) {
            if (-not $e.Name) { continue }
            [IO.Compression.ZipFileExtensions]::ExtractToFile($e, (Join-Path $dir $e.Name), $true)
        }
    } finally { $z.Dispose() }
    if (-not $UnityLibsZip) { Remove-Item $zip -Force -ErrorAction SilentlyContinue }
    Ok "Unity $ver 基础库已就绪"
}

function Get-GameStamp($game) {
    $ga = Get-Item (Join-Path $game "GameAssembly.dll")
    $md = Get-Item (Join-Path $game "furuyoni_digital_Data\il2cpp_data\Metadata\global-metadata.dat")
    return "$($ga.Length)|$($ga.LastWriteTimeUtc.Ticks)|$($md.Length)|$($md.LastWriteTimeUtc.Ticks)"
}

function Install-Interop($game) {
    Step "3/5 生成互操作 DLL（根据当前游戏版本，约 1~2 分钟）"
    $out = Join-Path $game "BepInEx\interop"
    $marker = Join-Path $out ".furuyoni_stamp"
    $stamp = Get-GameStamp $game
    if (-not $ForceInterop -and (Test-Path $marker) -and (Test-Path (Join-Path $out "Assembly-CSharp.dll")) -and ((Get-Content $marker -Raw).Trim() -eq $stamp)) {
        Ok "游戏没有更新，跳过"
        return
    }

    # 用 BepInEx 自带的 .NET 运行时来跑生成工具（用户不需要另装 .NET）
    $gameRt = Join-Path $game "dotnet"
    $deps = Get-Content (Join-Path $gameRt "Microsoft.NETCore.App.deps.json") -Raw
    $rtVer = [regex]::Match($deps, 'Microsoft\.NETCore\.App\.Runtime\.win-x64/([0-9.]+)').Groups[1].Value
    if (-not $rtVer) { $rtVer = "6.0.0" }
    $work = Join-Path $env:TEMP "FuruyoniReplayCapture_setup"
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
    $rt = Join-Path $work "rt"
    $fxr = New-Item -ItemType Directory -Force (Join-Path $rt "host\fxr\$rtVer")
    Copy-Item (Join-Path $Here "runtime\hostfxr.dll") $fxr
    $shared = New-Item -ItemType Directory -Force (Join-Path $rt "shared\Microsoft.NETCore.App\$rtVer")
    Copy-Item (Join-Path $gameRt "*") $shared -Recurse -Force
    $env:DOTNET_ROOT = $rt
    $env:DOTNET_MULTILEVEL_LOOKUP = "0"

    $dump = Join-Path $work "dump"
    New-Item -ItemType Directory -Force $dump | Out-Null
    Say "   Il2CppDumper 导出游戏结构…"
    $log = Join-Path $work "dumper.log"
    Run-Native (Join-Path $Here "Il2CppDumper\Il2CppDumper.exe") @((Join-Path $game "GameAssembly.dll"),
        (Join-Path $game "furuyoni_digital_Data\il2cpp_data\Metadata\global-metadata.dat"), $dump) $log | Out-Null
    if (-not (Test-Path (Join-Path $dump "DummyDll\Assembly-CSharp.dll"))) {
        Get-Content $log -Tail 20 | ForEach-Object { Say "   $_" DarkGray }
        throw "Il2CppDumper 失败（日志见上）"
    }

    Say "   生成互操作 DLL…"
    if (Test-Path $out) { Get-ChildItem $out -Force | Remove-Item -Recurse -Force }
    New-Item -ItemType Directory -Force $out | Out-Null
    $log2 = Join-Path $work "interopgen.log"
    $code = Run-Native (Join-Path $Here "InteropGen\InteropGen.exe") @((Join-Path $dump "DummyDll"), $out,
        (Join-Path $game "BepInEx\unity-libs"), (Join-Path $game "GameAssembly.dll")) $log2
    if ($code -ne 0 -or -not (Test-Path (Join-Path $out "Assembly-CSharp.dll"))) {
        Get-Content $log2 -Tail 20 | ForEach-Object { Say "   $_" DarkGray }
        throw "互操作 DLL 生成失败（日志见上）"
    }
    Set-Content $marker $stamp -Encoding ASCII
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
    Ok "完成（$((Get-ChildItem $out -Filter *.dll).Count) 个文件）"
}

function Install-Plugin($game) {
    Step "4/5 安装录像工具插件"
    $dst = New-Item -ItemType Directory -Force (Join-Path $game "BepInEx\plugins\$PluginName")
    Copy-Item (Join-Path $Here "plugin\$PluginName.dll") $dst -Force
    $backup = Join-Path $game "$PluginName-数据备份"
    $data = Join-Path $game "BepInEx\config\$PluginName"
    if ((Test-Path $backup) -and -not (Test-Path $data)) {
        Move-Item $backup $data
        Ok "已恢复之前卸载时备份的录像库数据（收藏/备注/段位）"
    }
    Ok "已安装 $((Get-Content (Join-Path $Here 'VERSION.txt') -Raw).Trim())"
}

function Uninstall-All($game) {
    Step "卸载"
    Say "  1 = 只删除录像工具（保留 BepInEx，适合还装了别的 mod 的情况）"
    Say "  2 = 连 BepInEx 一起删除（游戏完全恢复原样）"
    $choice = if ($Yes) { "2" } else { Read-Host "请选择 1 或 2（直接回车 = 2）" }
    $full = $choice -ne "1"

    $data = Join-Path $game "BepInEx\config\$PluginName"
    if ($full -and (Test-Path $data)) {
        if (Ask "保留录像库数据（收藏/备注/段位记录），下次安装时自动恢复？" $true) {
            $backup = Join-Path $game "$PluginName-数据备份"
            Remove-Item $backup -Recurse -Force -ErrorAction SilentlyContinue
            Move-Item $data $backup
            Ok "已备份到 $backup"
        }
    }
    Remove-Item (Join-Path $game "BepInEx\plugins\$PluginName") -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item (Join-Path $game "BepInEx\config\local.furuyoni.replaycapture.cfg") -Force -ErrorAction SilentlyContinue
    Remove-Item (Join-Path $game "BepInEx\cache\$PluginName") -Recurse -Force -ErrorAction SilentlyContinue
    if ($full) {
        foreach ($f in "BepInEx", "dotnet", "winhttp.dll", "doorstop_config.ini", ".doorstop_version", "changelog.txt") {
            Remove-Item (Join-Path $game $f) -Recurse -Force -ErrorAction SilentlyContinue
        }
        Ok "已删除录像工具和 BepInEx，游戏已恢复原样"
    } else {
        Ok "已删除录像工具"
    }
    Say "   游戏的录像文件（游戏目录\replay）没有动。" DarkGray
}

# ---------------------------------------------------------------- 主流程
try {
    try { Get-ChildItem $Here -Recurse -File | Unblock-File } catch { }
    $ver = (Get-Content (Join-Path $Here "VERSION.txt") -Raw).Trim()
    Say "Furuyoni 录像工具 $ver" White
    $game = Find-Game
    Say "游戏目录：$game" White
    Wait-GameClosed $game

    if ($Uninstall) {
        Uninstall-All $game
    } else {
        Install-BepInEx $game
        Install-UnityLibs $game
        Install-Interop $game
        Install-Plugin $game
        Step "5/5 完成"
        Ok "安装完成！进入游戏后主菜单左下角有「录像库」按钮，按 F9 打开控制面板。"
        Say "   游戏以后更新了（或者启动几秒就闪退），再双击一次「安装或更新.bat」即可。" Yellow
        if (Ask "现在启动游戏吗？" $false) { Start-Process "steam://rungameid/$AppId" }
    }
    Pause-Exit 0
}
catch {
    Write-Host ""
    Write-Host "出错了：$($_.Exception.Message)" -ForegroundColor Red
    Write-Host "可以把这个窗口截图发给作者。" -ForegroundColor DarkGray
    Pause-Exit 1
}
