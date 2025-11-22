# 测试mDNS服务发现 - 查询IPP打印机服务
Write-Host "======================================"
Write-Host "mDNS IPP打印机服务发现测试"
Write-Host "======================================"
Write-Host ""

# 方法1: 使用dns-sd查询IPP打印机服务
Write-Host "方法1: 使用dns-sd查询 _ipp._tcp.local 服务"
Write-Host "--------------------------------------"

try {
    $dnsSdPath = $null
    
    # 尝试查找dns-sd工具
    $paths = @(
        "dns-sd",
        "C:\Program Files\Bonjour\dns-sd.exe"
    )
    
    foreach ($p in $paths) {
        $cmd = Get-Command $p -ErrorAction SilentlyContinue
        if ($cmd) {
            $dnsSdPath = $cmd.Source
            break
        }
    }
    
    if ($null -eq $dnsSdPath) {
        Write-Host "警告：未找到dns-sd工具，跳过此测试"
        Write-Host ""
    } else {
        Write-Host "找到dns-sd工具: $dnsSdPath"
        Write-Host "开始查询（5秒后自动停止）..."
        Write-Host ""
        
        # 启动dns-sd查询进程
        $psi = New-Object System.Diagnostics.ProcessStartInfo
        $psi.FileName = $dnsSdPath
        $psi.Arguments = "-B _ipp _tcp"
        $psi.UseShellExecute = $false
        $psi.RedirectStandardOutput = $true
        $psi.RedirectStandardError = $true
        $psi.CreateNoWindow = $true
        
        $proc = [System.Diagnostics.Process]::Start($psi)
        
        # 等待5秒收集结果
        Start-Sleep -Seconds 5
        
        # 停止进程
        try {
            $proc.Kill()
            $proc.WaitForExit(2000)
        } catch {
            # 忽略
        }
        
        # 读取输出
        $output = $proc.StandardOutput.ReadToEnd()
        $errorOutput = $proc.StandardError.ReadToEnd()
        
        if ($output) {
            Write-Host "查询结果:"
            $lines = $output -split "`n"
            foreach ($line in $lines) {
                if ($line.Trim() -and $line -notmatch "^Timestamp" -and $line -notmatch "^Interface" -and $line -notmatch "^Browse") {
                    Write-Host "  $line"
                }
            }
            
            # 检查是否发现IPP打印机
            if ($output -match "_ipp\._tcp" -or $output -match "Pantum") {
                Write-Host ""
                Write-Host "✓ 成功发现IPP打印机服务！"
            } else {
                Write-Host ""
                Write-Host "未发现IPP打印机服务（可能需要更多时间或服务未正确注册）"
            }
        } else {
            Write-Host "未发现IPP打印机服务"
        }
        
        if ($errorOutput) {
            Write-Host "错误信息: $errorOutput"
        }
        
        Write-Host ""
    }
} catch {
    Write-Host "执行失败: $($_.Exception.Message)"
    Write-Host ""
}

# 方法2: 检查系统已安装的IPP打印机
Write-Host "方法2: 检查系统已安装的IPP打印机"
Write-Host "--------------------------------------"

try {
    $ippPrinters = Get-Printer -ErrorAction SilentlyContinue | Where-Object {
        $_.PortName -like "*ipp*" -or 
        $_.PortName -like "*631*" -or
        $_.PortName -like "*http*"
    }
    
    if ($ippPrinters) {
        Write-Host "找到以下IPP打印机:"
        $ippPrinters | Format-Table Name, PortName, DriverName -AutoSize
    } else {
        Write-Host "未发现已安装的IPP打印机"
    }
} catch {
    Write-Host "查询失败: $($_.Exception.Message)"
}

Write-Host ""
Write-Host "======================================"
Write-Host "测试完成"
Write-Host "======================================"
Write-Host ""
Write-Host "提示："
Write-Host "1. 如果看到 'Pantum-M6200W-Series-0001._ipp._tcp.local'，说明mDNS服务已注册"
Write-Host "2. 客户端可以通过 '设置 > 设备 > 打印机和扫描仪 > 添加打印机或扫描仪' 来自动发现"
Write-Host "3. 如果自动发现失败，可以手动添加打印机URI: http://服务器IP:631/printers/pantum-m6200w-series-0001"

