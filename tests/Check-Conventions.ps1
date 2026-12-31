$ErrorActionPreference = 'Stop'

# 仓库静态约定检查：不编译、不启动程序，只检查源码文本。
# 用法（仓库根目录）：pwsh -File .\tests\Check-Conventions.ps1

$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$src = Join-Path $repo 'src\OHelper.Wpf'
$core = Join-Path $repo 'src\OHelper.Core'
$findings = [System.Collections.Generic.List[string]]::new()

function Add-PatternFindings {
    param(
        [System.IO.FileInfo[]]$Files,
        [string]$Pattern,
        [string]$Message,
        [string]$ExceptFile = '',
        [string]$ExceptLinePattern = '',
        [hashtable]$Baseline = @{}
    )

    foreach ($match in ($Files | Select-String -Pattern $Pattern -CaseSensitive)) {
        if ($ExceptLinePattern -and $match.Line -match $ExceptLinePattern) { continue }
        $relative = [IO.Path]::GetRelativePath($repo, $match.Path).Replace('\', '/')
        if ($ExceptFile -and $relative -eq $ExceptFile) { continue }
        if ($Baseline.ContainsKey($relative)) {
            $allowed = @($Baseline[$relative])
            if ($match.Line.Trim() -in $allowed) { continue }
        }
        $findings.Add("${relative}:$($match.LineNumber)：$Message`n  $($match.Line.Trim())")
    }
}

$csFiles = @(Get-ChildItem -LiteralPath $src, $core -Recurse -Filter '*.cs' -File |
    Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' })
$xamlFiles = @(Get-ChildItem -LiteralPath $src -Recurse -Filter '*.xaml' -File |
    Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' })

# 同步等待的存量基线：按“文件 + 原语句”放行，只拦新增（§7.2）。
# 清理某条存量时同时从基线删掉，避免留下无效例外。
$legacySyncWait = @{
    'src/OHelper.Wpf/App.xaml.cs' = @(
        '_host?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(4));'
    )
    'src/OHelper.Wpf/Hosting/AppHost.cs' = @(
        '.Wait(TimeSpan.FromMilliseconds(1200));',
        'Transfers.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(1));'
    )
    'src/OHelper.Wpf/Hosting/CastSessionHost.cs' = @(
        '.Wait(TimeSpan.FromMilliseconds(900));'
    )
    'src/OHelper.Core/Discovery/ScpDiscovery.cs' = @(
        'task?.Wait(TimeSpan.FromSeconds(1));'
    )
    'src/OHelper.Wpf/Hosting/StabilityGuard.cs' = @(
        'if (op.Wait(TimeSpan.FromSeconds(2)) != DispatcherOperationStatus.Completed || !idle)'
    )
    'src/OHelper.Wpf/Earbuds/Devices/Redmi/RedmiSession.cs' = @(
        'if (!response.Task.Wait(TimeSpan.FromSeconds(5)))',
        'RcspMessage answer = response.Task.GetAwaiter().GetResult();',
        'if (!confirm.Task.Wait(TimeSpan.FromSeconds(5)))'
    )
    'src/OHelper.Wpf/Interop/TrayMessageWindow.cs' = @(
        '_ready.Wait(3000);'
    )
    'src/OHelper.Core/Infrastructure/Breadcrumbs.cs' = @(
        'while (reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())'
    )
}

Add-PatternFindings $csFiles '\basync\s+void\s+(?!On[A-Z_])[A-Za-z_][A-Za-z0-9_]*' `
    '非事件方法禁止 async void；请返回 Task 并由调用方处理异常'
Add-PatternFindings $csFiles '\bMessageBox\.Show\s*\(' `
    '常规界面统一使用 ConfirmWindow；仅命令行无控制台兜底例外' `
    'src/OHelper.Wpf/Hosting/QuickSendError.cs'
Add-PatternFindings $csFiles '\.Result\b' `
    '不要新增同步取异步结果的 .Result；请 await（后台协议线程的存量特例另行整改）'
Add-PatternFindings $csFiles '\.Wait\s*\(' `
    '不要新增同步等待 .Wait()；请 await（存量基线见脚本 legacySyncWait；启动/退出收尾需注释说明）' `
    -Baseline $legacySyncWait
Add-PatternFindings $csFiles 'GetAwaiter\(\)\.GetResult\(\)' `
    '不要新增 GetAwaiter().GetResult()；请 await（存量基线见脚本 legacySyncWait）' `
    -Baseline $legacySyncWait

Add-PatternFindings $xamlFiles 'FontSize="[0-9]+\.[0-9]+"' `
    '禁止使用零碎字号；改用 Typography 中已登记的字号'
Add-PatternFindings $xamlFiles '(Background|Foreground|BorderBrush)="#[0-9A-Fa-f]{6,8}"' `
    '页面画刷不得写死 hex；请在两个调色板中添加同名键后用 DynamicResource'
Add-PatternFindings $xamlFiles 'CornerRadius="(5|7|9|11|12|14)"' `
    '卡片/控件圆角只用 6/8/10；圆形头像、状态点、进度条等几何图形按实际尺寸设置' `
    -ExceptLinePattern 'x:Name="(Track|Knob)"'

$light = Join-Path $src 'Themes\Palette.Light.xaml'
$dark = Join-Path $src 'Themes\Palette.Dark.xaml'
$lightKeys = @((Select-String -LiteralPath $light -Pattern 'x:Key="([^"]+)"').Matches |
    ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique)
$darkKeys = @((Select-String -LiteralPath $dark -Pattern 'x:Key="([^"]+)"').Matches |
    ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique)
foreach ($key in $lightKeys) {
    if ($key -notin $darkKeys) { $findings.Add("深色 palette 缺少浅色已有键：$key") }
}
foreach ($key in $darkKeys) {
    if ($key -notin $lightKeys) { $findings.Add("浅色 palette 缺少深色已有键：$key") }
}

if ($findings.Count -gt 0) {
    Write-Host "约定检查失败（$($findings.Count) 项）：" -ForegroundColor Red
    $findings | ForEach-Object { Write-Host $_ }
    exit 1
}

Write-Host "约定检查通过：非事件 async void / MessageBox / .Result / .Wait() / GetAwaiter().GetResult()（存量基线除外）/ 零碎字号 / 写死画刷 / 非标准圆角 / 双主题键名均符合。" -ForegroundColor Green
