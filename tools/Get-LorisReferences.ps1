<#
.SYNOPSIS
从 VPet 官方仓库下载萝莉斯动作参考帧。
.DESCRIPTION
默认取普通和高潮各一组，每组均匀抽取 4 帧。-AllVariants 包含所选动作的所有列出变体。
-AllFrames 下载每组全部帧。保留源目录和原始文件名，跳过已存在的文件。
.EXAMPLE
./tools/Get-LorisReferences.ps1 -List
.EXAMPLE
./tools/Get-LorisReferences.ps1 -Action Music,MusicSingle,Yawn -Samples 5
.EXAMPLE
./tools/Get-LorisReferences.ps1 -Action Music,MusicSingle -AllVariants -AllFrames
#>
[CmdletBinding()]
param(
    [switch] $List,
    [string[]] $Action = @('Music', 'MusicSingle'),
    [ValidateRange(1, 1000)]
    [int] $Samples = 4,
    [switch] $AllVariants,
    [switch] $AllFrames,
    [string] $OutputDirectory = (Join-Path $PSScriptRoot '../artifacts/LorisReferences')
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$repository = 'LorisYounger/VPet'
$root = 'VPet-Simulator.Windows/mod/0000_core/pet/vup'
$actions = [ordered]@{
    Music       = @('听歌·普通',
        'Music/B/Happy/3', 'Music/B/Happy/4', 'Music/B/Happy_1', 'Music/B/Happy_2',
        'Music/B/Nomal/3', 'Music/B/Nomal/4', 'Music/B/Nomal/5', 'Music/B/Nomal_1', 'Music/B/Nomal_2',
        'Music/B/PoorCondition/1', 'Music/B/PoorCondition/2', 'Music/B/PoorCondition/3', 'Music/B/PoorCondition/5')
    MusicSingle = @('听歌·高潮', 'Music/Single/Happy', 'Music/Single/Nomal', 'Music/Single/PoorCondition')
    MusicStart  = @('听歌·开始', 'Music/A/Happy', 'Music/A/Nomal', 'Music/A/PoorCondition')
    MusicEnd    = @('听歌·结束', 'Music/C/Happy_1', 'Music/C/Happy_2', 'Music/C/Nomal_1',
        'Music/C/Nomal_2', 'Music/C/PoorCondition')
    Idle        = @('站立呼吸', 'Default/Happy/1')
    Yawn        = @('打哈欠', 'IDEL/yawning/Happy')
    Meow        = @('学猫叫', 'IDEL/Meow/Happy/1')
    Peek        = @('害羞偷看', 'IDEL/meowlook/Happy')
    Bubbles     = @('吹泡泡', 'IDEL/Bubbles/B')
    Tennis      = @('玩网球', 'IDEL/Tennis/Happy/B')
    Squat       = @('蹲下眨眼', 'IDEL/Squat/B_Nomal/1')
    Heart       = @('示爱', 'IDEL/happy_like520')
    Sit         = @('坐下待机', 'State/StateONE/B_Happy/1')
    Sleep       = @('睡觉', 'Sleep/B_Happy')
}

Write-Host "动画来源与授权条款（虚拟主播模拟器制作组） https://github.com/$repository#动画版权声明与授权"
if ($List) {
    foreach ($key in $actions.Keys) {
        [pscustomobject]@{ Action = $key; Name = $actions[$key][0]; Variants = $actions[$key].Count - 1; Default = $actions[$key][1] }
    }
    return
}

$selected = @($Action -split ',' | ForEach-Object { $_.Trim() } | Select-Object -Unique)
foreach ($key in $selected) {
    if ($key -ne 'All' -and !$actions.Contains($key)) {
        throw "未知动作「$key」，使用 -List 查看可选动作。"
    }
}
if ($selected -contains 'All') { $selected = $actions.Keys }
$directories = foreach ($key in $selected) {
    $actions[$key][1]
    if ($AllVariants) { $actions[$key] | Select-Object -Skip 2 }
}

# 一次读取目录树，保留原版文件名中的帧号和时长。
$index = Invoke-RestMethod -Uri "https://api.github.com/repos/$repository/git/trees/main?recursive=1" -TimeoutSec 60
if ($index.truncated) { throw '官方仓库目录列表不完整。' }
$outputRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
foreach ($directory in $directories) {
    $prefix = "$root/$directory/"
    $frames = @(foreach ($item in $index.tree) {
        if ($item.type -eq 'blob' -and $item.path.StartsWith($prefix, [StringComparison]::Ordinal)) {
            $name = $item.path.Substring($prefix.Length)
            if ($name -match '^[^/\\:]+\.png$') { $name }
        }
    })
    if (!$frames.Count) { throw "未找到参考帧 $directory" }
    # 同一组内文件名前缀可能变化，倒数第二段才是帧号。
    $frames = @($frames | Sort-Object { [int]($_ -split '_')[-2] })
    $count = if ($AllFrames) { $frames.Count } else { [Math]::Min($frames.Count, $Samples) }
    $destination = Join-Path $outputRoot $directory
    [void][IO.Directory]::CreateDirectory($destination)
    for ($i = 0; $i -lt $count; $i++) {
        $frame = [int][Math]::Round($i * ($frames.Count - 1) / [Math]::Max(1, $count - 1))
        $name = $frames[$frame]
        $file = Join-Path $destination $name
        if (Test-Path -LiteralPath $file) { Write-Host "已存在 $file"; continue }

        $uri = "https://raw.githubusercontent.com/$repository/main/$prefix$([Uri]::EscapeDataString($name))"
        $partial = "$file.$([Guid]::NewGuid()).part"
        try {
            Invoke-WebRequest -UseBasicParsing -Uri $uri -OutFile $partial -TimeoutSec 45
            [IO.File]::Move($partial, $file)
            Write-Host "已下载 $file"
        }
        finally {
            if (Test-Path -LiteralPath $partial) { Remove-Item -LiteralPath $partial }
        }
    }
}
