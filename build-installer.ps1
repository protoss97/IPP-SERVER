# ============================================================
#  IPP Server 打包脚本
#  用法：
#     powershell -ExecutionPolicy Bypass -File build-installer.ps1
#     powershell -ExecutionPolicy Bypass -File build-installer.ps1 -SkipBuild
#
#  产出（dist 目录）：
#     IppServerSetup-<版本>.exe      安装包（桌面/开始菜单快捷方式、卸载）
#     IppServer-<版本>-portable.zip  绿色版（解压即用）
# ============================================================

param(
    [switch]$SkipBuild,
    [string]$IsccPath = "",
    [string]$Version = ""
)

$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $PSScriptRoot
if (-not (Test-Path (Join-Path $root "IPPServer.sln"))) {
    $root = $PSScriptRoot
}
$project = Join-Path $root "IppServer.Host"
$output = Join-Path $project "bin\Release\net47"
$dist = Join-Path $root "dist"

# 版本号：优先用 -Version 参数；否则读取 AssemblyInfo.cs 中的 InformationalVersion
if ([string]::IsNullOrWhiteSpace($Version)) {
    $assemblyInfo = Join-Path $project "AssemblyInfo.cs"
    if (Test-Path $assemblyInfo) {
        $infoText = Get-Content $assemblyInfo -Raw -Encoding UTF8
        if ($infoText -match 'AssemblyInformationalVersion\("([^"]+)"\)') {
            $Version = $Matches[1]
        } elseif ($infoText -match 'AssemblyFileVersion\("([^"]+)"\)') {
            $Version = (($Matches[1] -split '\.') | Select-Object -First 3) -join '.'
        }
    }
}
$Version = "$Version".Trim() -replace '^[vV]', ''
if ($Version -notmatch '^\d+(\.\d+){1,3}$') {
    throw "无效的版本号：'$Version'（应为 2.1.2 这类格式）"
}

function Write-Step($text) {
    Write-Host ""
    Write-Host "=== $text ===" -ForegroundColor Cyan
}

Write-Step "版本：$Version"

# ---------- 1. 编译 ----------
if (-not $SkipBuild) {
    Write-Step "编译解决方案（Release / net47）"
    # dotnet 可能向 stderr 输出提示信息，临时放宽错误策略，改由退出码判断
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    & dotnet build (Join-Path $root "IPPServer.sln") -c Release -t:Rebuild -v q -nologo
    $buildExitCode = $LASTEXITCODE
    $ErrorActionPreference = $prevEap
    if ($buildExitCode -ne 0) {
        throw "编译失败（dotnet build 退出码 $buildExitCode）"
    }
}

$required = @(
    "IppServer.Host.exe",
    "IppServer.Host.exe.config",
    "PdfiumViewer.dll",
    "x64\pdfium.dll"
)

foreach ($file in $required) {
    if (-not (Test-Path (Join-Path $output $file))) {
        throw "缺少编译产物：$file（先执行不带 -SkipBuild 的完整构建）"
    }
}

# ---------- 2. 查找 ISCC ----------
Write-Step "查找 Inno Setup 编译器"

$candidates = @(
    $IsccPath,
    "D:\Program Files (x86)\Inno Setup 5\ISCC.exe",
    "C:\Program Files (x86)\Inno Setup 5\ISCC.exe",
    "C:\Program Files\Inno Setup 5\ISCC.exe",
    "D:\Program Files (x86)\Inno Setup 6\ISCC.exe",
    "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
    "C:\Program Files\Inno Setup 6\ISCC.exe"
) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }

$iscc = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) {
    throw "未找到 ISCC.exe（Inno Setup 编译器）。请用 -IsccPath 指定，例如：-IsccPath 'D:\Program Files (x86)\Inno Setup 5\ISCC.exe'"
}
Write-Host "  使用：$iscc"

# 简体中文是 Inno Setup 的非官方语言包，官方安装包不带。
# 有 ChineseSimp.isl 就编译中文版界面，没有就用 /DChineseISL 关掉中文，回退英文。
$chineseIsl = Join-Path (Split-Path $iscc) "Languages\ChineseSimp.isl"
$isccArgs = @("/DMyAppVersion=$Version")
if (Test-Path $chineseIsl) {
    $isccArgs += "/DChineseISL=1"
    Write-Host "  语言：简体中文 + 英文"
} else {
    Write-Host "  语言：英文（未找到 $chineseIsl）" -ForegroundColor Yellow
    Write-Host "        需要中文安装界面时，下载 Inno Setup 非官方简体中文语言包 ChineseSimplified.isl，" -ForegroundColor Yellow
    Write-Host "        复制为上面这个路径后重新打包即可" -ForegroundColor Yellow
}

# ---------- 3. 生成安装包 ----------
Write-Step "生成安装包"
if (-not (Test-Path $dist)) {
    New-Item -ItemType Directory -Path $dist | Out-Null
}

Get-ChildItem $dist -Filter "*.tmp" -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue

$issPath = Join-Path $PSScriptRoot "installer\installer.iss"
if (-not (Test-Path $issPath)) { throw "找不到安装脚本：$issPath" }
Write-Host "  脚本：$issPath"

# installer.iss 以 GBK(ANSI) 保存。在非中文代码页的系统（如 GitHub Actions 英文环境）
# 直接编译会让中文界面变成乱码，这里转成带 BOM 的 UTF-8 临时脚本再编译。
$compileIss = $issPath
$tempIss = $null
$ansiCp = (Get-ItemProperty "HKLM:\SYSTEM\CurrentControlSet\Control\Nls\CodePage" -ErrorAction SilentlyContinue).ACP
if ($ansiCp -and "$ansiCp" -ne "936") {
    $tempIss = Join-Path $PSScriptRoot "installer\installer.utf8.tmp.iss"
    $issText = [Text.Encoding]::GetEncoding(936).GetString([IO.File]::ReadAllBytes($issPath))
    [IO.File]::WriteAllText($tempIss, $issText, [System.Text.UTF8Encoding]::new($true))
    $compileIss = $tempIss
    Write-Host "  系统 ANSI 代码页为 $ansiCp，已生成 UTF-8 临时脚本用于编译"
}

# ISCC 会向 stderr 输出提示信息，临时放宽错误策略避免被 Stop 误判
$prevEap = $ErrorActionPreference
$ErrorActionPreference = "Continue"
try {
    & $iscc @isccArgs $compileIss
    $isccExitCode = $LASTEXITCODE
} finally {
    $ErrorActionPreference = $prevEap
    if ($tempIss -and (Test-Path $tempIss)) {
        Remove-Item $tempIss -Force -ErrorAction SilentlyContinue
    }
}
if ($isccExitCode -ne 0) {
    throw "Inno Setup 编译失败"
}

$setup = Join-Path $dist "IppServerSetup-$Version.exe"
if (-not (Test-Path $setup)) {
    throw "未生成安装包：$setup"
}

# ---------- 4. 生成绿色版 ----------
Write-Step "生成绿色版 ZIP"

$portableDir = Join-Path $dist "portable\IppServer"
if (Test-Path (Join-Path $dist "portable")) {
    Remove-Item (Join-Path $dist "portable") -Recurse -Force
}
New-Item -ItemType Directory -Path (Join-Path $portableDir "x64") -Force | Out-Null

Copy-Item (Join-Path $output "IppServer.Host.exe") $portableDir -Force
Copy-Item (Join-Path $output "IppServer.Host.exe.config") $portableDir -Force
Copy-Item (Join-Path $output "PdfiumViewer.dll") $portableDir -Force
Copy-Item (Join-Path $output "x64\pdfium.dll") (Join-Path $portableDir "x64") -Force
Copy-Item (Join-Path $root "README.md") $portableDir -Force

$zip = Join-Path $dist "IppServer-$Version-portable.zip"
if (Test-Path $zip) {
    Remove-Item $zip -Force
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    (Join-Path $dist "portable"),
    $zip,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $false)

# ---------- 5. 汇总 ----------
Write-Step "打包完成"

Get-ChildItem $dist -File | Where-Object { $_.Extension -in @(".exe", ".zip") } | ForEach-Object {
    Write-Host ("  {0,-34} {1,10:N2} MB" -f $_.Name, ($_.Length / 1MB))
}

Write-Host ""
Write-Host "  安装包：$setup"
Write-Host "  绿色版：$zip"
Write-Host ""
Write-Host "  提示：安装包未签名，首次运行可能出现 SmartScreen 提示，选择「仍要运行」即可。" -ForegroundColor Yellow
