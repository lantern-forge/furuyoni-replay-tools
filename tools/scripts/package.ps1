# 编译插件并打包发布用的 zip：
#   dist\FuruyoniReplayCapture-v<版本>-installer.zip  一键安装包（给玩家，推荐）
#   dist\FuruyoniReplayCapture-v<版本>.zip            只有插件 DLL（已经装好 BepInEx 的人用）
# 用法：powershell -ExecutionPolicy Bypass -File tools\scripts\package.ps1
# 需要：tools\BepInEx_pkg\（BepInEx be793 解压）、tools\Il2CppDumper\、本机装有 .NET 6（取 hostfxr.dll）
$ErrorActionPreference = "Stop"
$root = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$tools = Join-Path $root "tools"
$ver = (Select-String -Path (Join-Path $root "ReplayCapture\Plugin.cs") -Pattern 'Version = "([^"]+)"').Matches[0].Groups[1].Value
$name = "FuruyoniReplayCapture"
$dist = Join-Path $root "dist"
New-Item -ItemType Directory -Force $dist | Out-Null
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem

function New-Zip($zipPath, $srcDir, $prefix) {
    # 条目路径用正斜杠（PowerShell 5.1 的 Compress-Archive 会写反斜杠，别的解压工具不认）
    Remove-Item -Force $zipPath -ErrorAction SilentlyContinue
    $z = [IO.Compression.ZipFile]::Open($zipPath, "Create")
    try {
        $base = (Resolve-Path $srcDir).Path.TrimEnd("\") + "\"
        foreach ($f in Get-ChildItem $srcDir -Recurse -File -Force) {
            $rel = $prefix + $f.FullName.Substring($base.Length).Replace("\", "/")
            [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($z, $f.FullName, $rel, "Optimal") | Out-Null
        }
    } finally { $z.Dispose() }
}

Write-Host "编译插件 v$ver"
dotnet build (Join-Path $root "ReplayCapture") -c Release --nologo -v q -p:SkipDeploy=true -p:WebViewer=false -p:LocalAddons=false
if ($LASTEXITCODE -ne 0) { throw "插件编译失败" }
Write-Host "编译 InteropGen"
dotnet build (Join-Path $tools "InteropGen") -c Release --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "InteropGen 编译失败" }
$dll = Join-Path $root "ReplayCapture\bin\Release\net6.0\$name.dll"

# ---- 只有插件的 zip
$stage = Join-Path $dist "stage"
Remove-Item -Recurse -Force $stage -ErrorAction SilentlyContinue
$p = New-Item -ItemType Directory -Force (Join-Path $stage "BepInEx\plugins\$name")
Copy-Item $dll $p
New-Zip (Join-Path $dist "$name-v$ver.zip") $stage ""
Remove-Item -Recurse -Force $stage

# ---- 一键安装包
$pkg = Join-Path $tools "BepInEx_pkg"
$dumper = Join-Path $tools "Il2CppDumper\Il2CppDumper.exe"
if (-not (Test-Path (Join-Path $pkg "BepInEx\core\BepInEx.Unity.IL2CPP.dll"))) { throw "缺少 tools\BepInEx_pkg（BepInEx be793 解压到这里）" }
if (-not (Test-Path $dumper)) { throw "缺少 tools\Il2CppDumper\Il2CppDumper.exe" }
$fxr = Get-ChildItem (Join-Path $env:ProgramFiles "dotnet\host\fxr") -Directory -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -like "6.*" } | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
if (-not $fxr) { throw "本机没有 .NET 6（找不到 Program Files\dotnet\host\fxr\6.*\hostfxr.dll）" }

$top = Join-Path $stage "$name-v$ver"
$files = New-Item -ItemType Directory -Force (Join-Path $top "files")
$inst = Join-Path $root "installer"
Copy-Item (Join-Path $inst "安装或更新.bat"), (Join-Path $inst "卸载.bat"), (Join-Path $inst "使用说明.txt") $top
Copy-Item (Join-Path $inst "install.ps1"), (Join-Path $inst "THIRD-PARTY-NOTICES.txt") $files
Set-Content (Join-Path $files "VERSION.txt") "v$ver" -Encoding ASCII

$bep = New-Item -ItemType Directory -Force (Join-Path $files "BepInEx-pkg")
foreach ($item in "BepInEx", "dotnet", "winhttp.dll", "doorstop_config.ini", ".doorstop_version", "changelog.txt") {
    $s = Join-Path $pkg $item
    if (Test-Path $s) { Copy-Item $s $bep -Recurse -Force }
}
New-Item -ItemType Directory -Force (Join-Path $files "plugin") | Out-Null
Copy-Item $dll (Join-Path $files "plugin")

$d = New-Item -ItemType Directory -Force (Join-Path $files "Il2CppDumper")
Copy-Item $dumper $d
$cfg = Get-Content (Join-Path $tools "Il2CppDumper\config.json") -Raw
$cfg = $cfg -replace '"RequireAnyKey"\s*:\s*true', '"RequireAnyKey": false'
[IO.File]::WriteAllText((Join-Path $d "config.json"), $cfg)

$g = New-Item -ItemType Directory -Force (Join-Path $files "InteropGen")
Get-ChildItem (Join-Path $tools "InteropGen\bin\Release\net6.0") -File | Where-Object { $_.Extension -ne ".pdb" } | Copy-Item -Destination $g

$r = New-Item -ItemType Directory -Force (Join-Path $files "runtime")
Copy-Item (Join-Path $fxr.FullName "hostfxr.dll") $r

$zip = Join-Path $dist "$name-v$ver-installer.zip"
New-Zip $zip $stage ""
Remove-Item -Recurse -Force $stage
Write-Host ("已生成：`n  {0} ({1:N1} MB)`n  {2}" -f $zip, ((Get-Item $zip).Length / 1MB), (Join-Path $dist "$name-v$ver.zip"))
