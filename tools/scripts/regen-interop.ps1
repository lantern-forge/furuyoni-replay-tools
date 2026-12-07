# 重新生成 BepInEx 互操作 DLL（游戏每次更新后运行一次，运行前先关闭游戏）。
# 用法：powershell -ExecutionPolicy Bypass -File tools\scripts\regen-interop.ps1 [-GameDir "<游戏目录>"]
param(
    [string]$GameDir = (Join-Path $PSScriptRoot "..\..\..\Furuyoni Digital"),
    [string]$DumpDir = (Join-Path $PSScriptRoot "..\..\analysis\dump"),
    [string]$OutDir = ""
)
$ErrorActionPreference = "Stop"
$GameDir = (Resolve-Path $GameDir).Path
if (-not $OutDir) { $OutDir = Join-Path $GameDir "BepInEx\interop" }
$tools = Resolve-Path (Join-Path $PSScriptRoot "..")
$dumper = Join-Path $tools "Il2CppDumper\Il2CppDumper.exe"
if (-not (Test-Path $dumper)) {
    throw "找不到 $dumper`n请从 https://github.com/Perfare/Il2CppDumper/releases 下载 v6.7.46（net6-win）解压到 tools\Il2CppDumper\，并把 config.json 里的 RequireAnyKey 设为 false。"
}
if (Get-Process furuyoni_digital -ErrorAction SilentlyContinue | Where-Object { $_.WorkingSet64 -gt 100MB }) {
    if ($OutDir -eq (Join-Path $GameDir "BepInEx\interop")) { throw "请先关闭游戏（互操作 DLL 被游戏占用）。" }
}

Write-Host "[1/3] Il2CppDumper 导出 -> $DumpDir"
New-Item -ItemType Directory -Force $DumpDir | Out-Null
& $dumper (Join-Path $GameDir "GameAssembly.dll") (Join-Path $GameDir "furuyoni_digital_Data\il2cpp_data\Metadata\global-metadata.dat") $DumpDir
if ($LASTEXITCODE -ne 0 -or -not (Test-Path (Join-Path $DumpDir "DummyDll"))) { throw "Il2CppDumper 失败" }

Write-Host "[2/3] 编译 InteropGen"
dotnet build (Join-Path $tools "InteropGen") -c Release -p:GameDir="$GameDir" --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "InteropGen 编译失败" }

Write-Host "[3/3] 生成互操作 DLL -> $OutDir"
dotnet (Join-Path $tools "InteropGen\bin\Release\net6.0\InteropGen.dll") (Join-Path $DumpDir "DummyDll") $OutDir (Join-Path $GameDir "BepInEx\unity-libs") (Join-Path $GameDir "GameAssembly.dll")
if ($LASTEXITCODE -ne 0) { throw "InteropGen 失败" }
Write-Host "完成。接着重新编译插件：dotnet build ReplayCapture -c Release"
