# 验证mDNS服务发现
Write-Host "======================================"
Write-Host "验证IPP打印机mDNS服务发现"
Write-Host "======================================"
Write-Host ""

# 1. 检查dns-sd注册进程
Write-Host "1. 检查dns-sd注册进程状态..."
$regProcesses = Get-WmiObject Win32_Process | Where-Object {
    $_.Name -eq "dns-sd.exe" -and $_.CommandLine -like "*-R*Pantum*"
}

if ($regProcesses) {
    foreach ($proc in $regProcesses) {
        Write-Host "  ✓ 发现注册进程 (ID: $($proc.ProcessId))"
        Write-Host "    命令: $($proc.CommandLine)"
    }
} else {
    Write-Host "  ✗ 未发现注册进程"
}

Write-Host ""

# 2. 查询IPP打印机服务
Write-Host "2. 查询IPP打印机服务（等待8秒）..."
Write-Host "   使用命令: dns-sd -B _ipp._tcp"
Write-Host ""

$queryPsi = New-Object System.Diagnostics.ProcessStartInfo
$queryPsi.FileName = "dns-sd"
$queryPsi.Arguments = "-B _ipp._tcp"
$queryPsi.UseShellExecute = $false
$queryPsi.RedirectStandardOutput = $true
$queryPsi.RedirectStandardError = $true
$queryPsi.CreateNoWindow = $true

try {
    $queryProc = [System.Diagnostics.Process]::Start($queryPsi)
    Start-Sleep -Seconds 8
    $queryProc.Kill()
    $queryProc.WaitForExit(1000)
    
    $queryOutput = $queryProc.StandardOutput.ReadToEnd()
    $queryError = $queryProc.StandardError.ReadToEnd()
    
    Write-Host "查询结果："
    if ($queryOutput) {
        $lines = $queryOutput -split "`n" | Where-Object { $_.Trim() -ne "" }
        $foundService = $false
        
        foreach ($line in $lines) {
            $line = $line.Trim()
            # 过滤掉时间戳和接口信息行
            if ($line -notmatch "^Timestamp" -and 
                $line -notmatch "^Interface" -and 
                $line -notmatch "^Browse" -and
                $line -ne "") {
                
                Write-Host "  $line"
                
                # 检查是否发现IPP打印机服务
                if ($line -match "Pantum|_ipp\._tcp|\.local" -and $line -notmatch "^Timestamp|^Interface") {
                    $foundService = $true
                }
            }
        }
        
        Write-Host ""
        if ($foundService) {
            Write-Host "  ✓ 成功发现IPP打印机服务！"
        } else {
            Write-Host "  ? 未在输出中明确看到服务（可能格式不同）"
            Write-Host "     请查看上面的输出内容"
        }
    } else {
        Write-Host "  ✗ 查询无输出"
    }
    
    if ($queryError -and $queryError.Trim() -ne "") {
        Write-Host ""
        Write-Host "错误信息："
        Write-Host "  $queryError"
    }
} catch {
    Write-Host "执行查询失败: $($_.Exception.Message)"
}

Write-Host ""
Write-Host "======================================"
Write-Host "3. 检查系统打印机发现服务"
Write-Host "======================================"

try {
    # 检查Windows打印机发现服务
    $spooler = Get-Service -Name Spooler -ErrorAction SilentlyContinue
    if ($spooler) {
        Write-Host "打印后台处理程序服务状态: $($spooler.Status)"
    }
    
    # 检查IPP打印机
    $ippPrinters = Get-Printer -ErrorAction SilentlyContinue | Where-Object {
        $_.PortName -like "*ipp*" -or $_.PortName -like "*631*"
    }
    
    if ($ippPrinters) {
        Write-Host ""
        Write-Host "已安装的IPP打印机："
        $ippPrinters | Format-Table Name, PortName -AutoSize
    }
} catch {
    Write-Host "检查失败: $($_.Exception.Message)"
}

Write-Host ""
Write-Host "======================================"
Write-Host "测试完成"
Write-Host "======================================"

