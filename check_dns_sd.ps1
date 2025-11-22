# 检查当前dns-sd注册命令
Write-Host "======================================"
Write-Host "检查当前dns-sd注册状态"
Write-Host "======================================"
Write-Host ""

# 获取所有dns-sd进程的命令行
$processes = Get-WmiObject Win32_Process | Where-Object {$_.Name -eq "dns-sd.exe"}
if ($processes) {
    Write-Host "发现以下dns-sd进程："
    foreach ($proc in $processes) {
        Write-Host ""
        Write-Host "进程ID: $($proc.ProcessId)"
        Write-Host "命令行: $($proc.CommandLine)"
        Write-Host "---"
    }
} else {
    Write-Host "未发现dns-sd进程"
}

Write-Host ""
Write-Host "======================================"
Write-Host "测试正确的查询命令"
Write-Host "======================================"
Write-Host ""
Write-Host "正确的查询命令应该是："
Write-Host "  dns-sd -B _ipp._tcp"
Write-Host ""
Write-Host "注意：_ipp和_tcp之间没有空格，只有一个下划线"
Write-Host ""

# 测试查询
Write-Host "开始查询（5秒后自动停止）..."
$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = "dns-sd"
$psi.Arguments = "-B _ipp._tcp"
$psi.UseShellExecute = $false
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardError = $true
$psi.CreateNoWindow = $true

try {
    $proc = [System.Diagnostics.Process]::Start($psi)
    Start-Sleep -Seconds 5
    $proc.Kill()
    $proc.WaitForExit(1000)
    
    $output = $proc.StandardOutput.ReadToEnd()
    $error = $proc.StandardError.ReadToEnd()
    
    Write-Host "查询结果："
    if ($output) {
        $lines = $output -split "`n"
        $found = $false
        foreach ($line in $lines) {
            if ($line -match "Pantum|_ipp|Registering|Add") {
                Write-Host "  $line"
                $found = $true
            }
        }
        if (!$found) {
            Write-Host "  未发现IPP打印机服务"
        }
    } else {
        Write-Host "  无输出"
    }
    
    if ($error) {
        Write-Host "错误信息：$error"
    }
} catch {
    Write-Host "执行失败: $($_.Exception.Message)"
}

