<#
.SYNOPSIS
    在 Win7 服务端上自动完成：停止服务 -> 释放端口 -> 备份 -> 替换 exe -> 启动 -> 验证。

.DESCRIPTION
    用于远程/无鼠标场景下的部署。要点：
      1. 先杀 IppServer.Host.exe，再清理它遗留的 dns-sd.exe 孤儿进程
         （这些孤儿会继承监听句柄，导致 9100 端口被锁、新实例启动失败）。
      2. 轮询等待 631 / 9100 真正释放，而不是盲等固定秒数。
      3. 通过一次性的计划任务在“交互式会话”里启动（GUI 对用户可见），
         启动成功后立刻删除该任务，不在系统里留垃圾。
      4. 最后校验进程、会话、端口、版本与日志。

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File C:\IppDev\deploy-win7.ps1
#>

param(
    [string]$SourceExe  = 'C:\IppDev\IppServer.Host.exe',
    [string]$TargetExe  = 'C:\Users\win\Desktop\IppServer.Host.exe',
    [string]$BackupDir  = 'C:\IppDev\backup',
    [string]$TaskName   = 'IppServerRunOnce',
    [int]$PortWaitSeconds = 30,
    [int]$StartWaitSeconds = 20
)

$ErrorActionPreference = 'Continue'
$script:lines = New-Object System.Collections.ArrayList
function E([string]$s) { [void]$script:lines.Add($s); Write-Host $s }
function Exit-With([int]$code) {
    $path = 'C:\IppDev\deploy_result.txt'
    $script:lines | Out-File $path -Encoding UTF8
    E ("[result] " + $path)
    exit $code
}

function Get-ListenerPids([int]$port) {
    $pids = @()
    $pattern = ':' + $port + ' '
    netstat -ano | Select-String $pattern | ForEach-Object {
        $parts = ($_.Line.Trim() -split '\s+')
        if ($parts.Length -ge 5 -and $parts[3] -eq 'LISTENING') {
            $pids += [int]$parts[4]
        }
    }
    return $pids
}

# Win7 只有 PowerShell 2.0，没有 Get-FileHash，这里自己算
function Get-Md5([string]$path) {
    $md5 = [System.Security.Cryptography.MD5]::Create()
    $fs = [System.IO.File]::OpenRead($path)
    try {
        $hash = $md5.ComputeHash($fs)
    } finally {
        $fs.Close()
        try { $md5.Clear() } catch { }
    }
    return ([BitConverter]::ToString($hash)).Replace('-', '')
}

E "======================================================"
E (" deploy start: " + (Get-Date).ToString('yyyy-MM-dd HH:mm:ss'))
E "======================================================"

# ---------------------------------------------------------------- 0) 前置检查
E ""
E "[0] pre-check"
if (-not (Test-Path $SourceExe)) {
    E ("  ERROR: source exe not found: " + $SourceExe)
    Exit-With 2
}
E ("  source : " + $SourceExe + "  version=" + (Get-Item $SourceExe).VersionInfo.FileVersion + "  size=" + (Get-Item $SourceExe).Length)
E ("  target : " + $TargetExe)
if (-not (Test-Path $BackupDir)) { New-Item -ItemType Directory -Force $BackupDir | Out-Null }

# ---------------------------------------------------------------- 1) 停止服务
E ""
E "[1] stop service"
$procs = Get-WmiObject Win32_Process -Filter "Name='IppServer.Host.exe'"
if ($procs -eq $null) {
    E "  no running instance"
} else {
    foreach ($p in $procs) {
        E ("  terminate pid=" + $p.ProcessId + " session=" + $p.SessionId)
        $p.Terminate() | Out-Null
    }
}
Start-Sleep -Seconds 2

# 清理 dns-sd 孤儿（它们会继承监听句柄，锁住 9100）
E "  clean orphan dns-sd.exe"
$dns = Get-WmiObject Win32_Process -Filter "Name='dns-sd.exe'"
if ($dns -eq $null) {
    E "    none"
} else {
    foreach ($d in $dns) {
        E ("    terminate pid=" + $d.ProcessId)
        $d.Terminate() | Out-Null
    }
}

# ---------------------------------------------------------------- 2) 等端口释放
E ""
E "[2] wait for ports to be released"
$sw = [System.Diagnostics.Stopwatch]::StartNew()
$released = $false
while ($sw.Elapsed.TotalSeconds -lt $PortWaitSeconds) {
    $p631  = @(Get-ListenerPids 631)
    $p9100 = @(Get-ListenerPids 9100)
    if ($p631.Count -eq 0 -and $p9100.Count -eq 0) {
        $released = $true
        break
    }
    Start-Sleep -Milliseconds 500
}
$sw.Stop()
if ($released) {
    E ("  ports free after " + [int]$sw.Elapsed.TotalSeconds + "s")
} else {
    E "  WARNING: ports still held:"
    E ("    631  -> " + ((@(Get-ListenerPids 631)) -join ', '))
    E ("    9100 -> " + ((@(Get-ListenerPids 9100)) -join ', '))
}

# ---------------------------------------------------------------- 3) 备份
E ""
E "[3] backup current exe"
if (Test-Path $TargetExe) {
    $stamp = (Get-Item $TargetExe).LastWriteTime.ToString('yyyyMMdd-HHmmss')
    $ver = (Get-Item $TargetExe).VersionInfo.FileVersion
    $backup = Join-Path $BackupDir ('IppServer.Host.' + $ver + '.' + $stamp + '.exe')
    Copy-Item $TargetExe $backup -Force
    E ("  saved: " + $backup)
} else {
    E "  no existing exe to backup"
}

# ---------------------------------------------------------------- 4) 替换
E ""
E "[4] replace exe"
$srcHash = Get-Md5 $SourceExe
Copy-Item $SourceExe $TargetExe -Force

# PDF 渲染所需原生库（PdfiumViewer 会从 exe 同级的 x64 目录加载）
$sourceNativeDir = Join-Path (Split-Path $SourceExe -Parent) 'x64'
$targetNativeDir = Join-Path (Split-Path $TargetExe -Parent) 'x64'
# PdfiumViewer 托管库（未嵌入 exe，需与 exe 同目录）
$sourceViewer = Join-Path (Split-Path $SourceExe -Parent) 'PdfiumViewer.dll'
$targetViewer = Join-Path (Split-Path $TargetExe -Parent) 'PdfiumViewer.dll'
if (Test-Path $sourceViewer) {
    Copy-Item $sourceViewer $targetViewer -Force
    Write-Host "  已复制 PdfiumViewer.dll -> $targetViewer"
}
if (Test-Path (Join-Path $sourceNativeDir 'pdfium.dll')) {
    New-Item -ItemType Directory -Path $targetNativeDir -Force | Out-Null
    Copy-Item (Join-Path $sourceNativeDir 'pdfium.dll') (Join-Path $targetNativeDir 'pdfium.dll') -Force
    Write-Host "  已复制 pdfium.dll -> $targetNativeDir"
}
$dstHash = Get-Md5 $TargetExe
E ("  source md5 = " + $srcHash)
E ("  target md5 = " + $dstHash)
if ($srcHash -ne $dstHash) {
    E "  ERROR: hash mismatch, deploy aborted"
    Exit-With 3
}
E ("  deployed version = " + (Get-Item $TargetExe).VersionInfo.FileVersion)

# ---------------------------------------------------------------- 5) 启动
E ""
E "[5] start (transient scheduled task, interactive session)"
cmd /c ("schtasks /delete /tn " + $TaskName + " /f") 2>&1 | Out-Null
cmd /c ("schtasks /create /tn " + $TaskName + " /tr " + $TargetExe + " /sc once /st 00:00 /it /f") 2>&1 | ForEach-Object { E ("  create: " + $_) }
cmd /c ("schtasks /run /tn " + $TaskName) 2>&1 | ForEach-Object { E ("  run: " + $_) }

$started = $null
$sw2 = [System.Diagnostics.Stopwatch]::StartNew()
while ($sw2.Elapsed.TotalSeconds -lt $StartWaitSeconds) {
    Start-Sleep -Seconds 1
    $started = Get-WmiObject Win32_Process -Filter "Name='IppServer.Host.exe'"
    if ($started -ne $null) { break }
}
$sw2.Stop()

if ($started -eq $null) {
    E "  scheduled task did not start it, falling back to WMI create (session 0, GUI invisible)"
    $w = [wmiclass]'Win32_Process'
    $r = $w.Create($TargetExe)
    E ("  wmic returnValue=" + $r.ReturnValue + " pid=" + $r.ProcessId)
    Start-Sleep -Seconds $StartWaitSeconds
    $started = Get-WmiObject Win32_Process -Filter "Name='IppServer.Host.exe'"
}

# 启动成功后删除任务，不留垃圾
cmd /c ("schtasks /delete /tn " + $TaskName + " /f") 2>&1 | Out-Null

# ---------------------------------------------------------------- 6) 验证
E ""
E "[6] verify"
if ($started -eq $null) {
    E "  FAILED: process is not running"
    Exit-With 4
}
foreach ($p in $started) {
    E ("  pid=" + $p.ProcessId + " session=" + $p.SessionId + " path=" + $p.ExecutablePath)
}
$appPid = @($started)[0].ProcessId

# 程序启动后需要几秒才真正绑定端口，这里轮询等待，避免"抢跑"误判
$sw3 = [System.Diagnostics.Stopwatch]::StartNew()
$l631 = @()
$l9100 = @()
while ($sw3.Elapsed.TotalSeconds -lt $PortWaitSeconds) {
    $l631  = @(Get-ListenerPids 631)
    $l9100 = @(Get-ListenerPids 9100)
    if ($l631.Count -gt 0 -and ($l9100 -contains $appPid)) {
        break
    }
    Start-Sleep -Milliseconds 500
}
$sw3.Stop()
E ("  listeners ready after " + [int]$sw3.Elapsed.TotalSeconds + "s")
E ("  631   listening pids: " + ($(if ($l631.Count)  { $l631 -join ',' }  else { 'NONE' })))
E ("  9100  listening pids: " + ($(if ($l9100.Count) { $l9100 -join ',' } else { 'NONE' })))

if ($l631.Count -eq 0) {
    E "  WARNING: 631 is not listening"
}
if ($l9100 -notcontains $appPid) {
    E ("  WARNING: 9100 is not owned by the new process (pid " + $appPid + ")")
}

# ---------------------------------------------------------------- 7) 日志
E ""
E "[7] log tail"
$logFile = Get-ChildItem 'C:\ProgramData\IppServer\logs\ipp-*.log' -ErrorAction SilentlyContinue |
           Sort-Object LastWriteTime -Descending | Select-Object -First 1
if ($logFile -eq $null) {
    E "  (no log file)"
} else {
    E ("  file: " + $logFile.FullName)
    Get-Content $logFile.FullName | Select-Object -Last 25 | ForEach-Object { E ("  " + $_) }
}

E ""
E "======================================================"
E " deploy done"
E "======================================================"
Exit-With 0
