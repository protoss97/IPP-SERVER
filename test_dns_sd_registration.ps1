# 测试dns-sd注册命令
Write-Host "======================================"
Write-Host "测试 dns-sd IPP 打印机服务注册"
Write-Host "======================================"
Write-Host ""

# 先停止可能存在的测试服务
Write-Host "1. 检查当前运行中的dns-sd进程..."
Get-Process | Where-Object {$_.ProcessName -eq "dns-sd"} | ForEach-Object {
    $cmdLine = (Get-WmiObject Win32_Process -Filter "ProcessId = $($_.Id)").CommandLine
    Write-Host "  进程ID: $($_.Id), 命令: $cmdLine"
}

Write-Host ""
Write-Host "2. 测试注册命令（以管理员权限运行）..."
Write-Host "  命令: dns-sd -R 'Test-Printer' _ipp._tcp local 631 'rp=printers/test ty=Test Printer'"
Write-Host ""

# 测试注册
$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = "dns-sd"
$psi.Arguments = "-R 'Test-Printer' _ipp._tcp local 631 'rp=printers/test ty=Test Printer'"
$psi.UseShellExecute = $false
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardError = $true
$psi.CreateNoWindow = $true

try {
    $proc = [System.Diagnostics.Process]::Start($psi)
    Start-Sleep -Seconds 2
    
    $output = $proc.StandardOutput.ReadToEnd()
    $error = $proc.StandardError.ReadToEnd()
    
    Write-Host "注册结果:"
    if ($output) { Write-Host "  输出: $output" }
    if ($error) { Write-Host "  错误: $error" }
    Write-Host "  进程是否运行: $(if ($proc.HasExited) { '否' } else { '是 (进程ID: ' + $proc.Id + ')' })"
    
    if (!$proc.HasExited) {
        Write-Host ""
        Write-Host "3. 测试查询服务（等待3秒后查询）..."
        Start-Sleep -Seconds 3
        
        $queryPsi = New-Object System.Diagnostics.ProcessStartInfo
        $queryPsi.FileName = "dns-sd"
        $queryPsi.Arguments = "-B _ipp._tcp"
        $queryPsi.UseShellExecute = $false
        $queryPsi.RedirectStandardOutput = $true
        $queryPsi.RedirectStandardError = $true
        $queryPsi.CreateNoWindow = $true
        
        $queryProc = [System.Diagnostics.Process]::Start($queryPsi)
        Start-Sleep -Seconds 5
        $queryProc.Kill()
        
        $queryOutput = $queryProc.StandardOutput.ReadToEnd()
        $queryError = $queryProc.StandardError.ReadToEnd()
        
        Write-Host "查询结果:"
        if ($queryOutput) { 
            Write-Host $queryOutput
            if ($queryOutput -match "Test-Printer") {
                Write-Host "✓ 成功找到注册的服务！"
            } else {
                Write-Host "✗ 未找到注册的服务"
            }
        }
        if ($queryError) { Write-Host "  错误: $queryError" }
        
        # 停止测试服务
        Write-Host ""
        Write-Host "4. 停止测试服务..."
        $proc.Kill()
        Write-Host "  测试服务已停止"
    }
    
} catch {
    Write-Host "执行失败: $($_.Exception.Message)"
}

Write-Host ""
Write-Host "======================================"
Write-Host "提示："
Write-Host "  - dns-sd注册服务不需要管理员权限"
Write-Host "  - 但防火墙规则添加需要管理员权限"
Write-Host "  - 在同一台机器上查询可能需要几秒钟时间"
Write-Host "======================================"

