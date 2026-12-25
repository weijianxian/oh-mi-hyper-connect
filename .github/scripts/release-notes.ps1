param(
    [Parameter(Mandatory)][ValidatePattern('\A[0-9]+\.[0-9]+\.[0-9]+\z')][string]$Version,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9]+\z')][string]$BuildNumber,
    [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string]$OutputPath
)

$ErrorActionPreference = 'Stop'
$encoding = [Console]::OutputEncoding
try {
    [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
    # 只沿第一父链查找上一版，收集变更时仍包含合入的侧分支提交。
    $decorations = git log --first-parent --skip=1 --no-show-signature --no-color `
        --decorate=full '--decorate-refs=refs/tags/v*' '--format=%D' HEAD --
    if ($LASTEXITCODE -ne 0) { throw "git log 读取版本标签失败，退出码 $LASTEXITCODE" }
    $previous = $decorations -split ',? ' | Where-Object {
        $_ -cmatch '^refs/tags/v[0-9]+\.[0-9]+\.[0-9]+$'
    } | Select-Object -First 1
    $range = $previous ? "$previous..HEAD" : 'HEAD'
    $commits = git log --no-merges --no-show-signature --encoding=UTF-8 '--format=%H%x09%s' $range --
    if ($LASTEXITCODE -ne 0) { throw "git log 读取提交失败，退出码 $LASTEXITCODE" }
} finally {
    [Console]::OutputEncoding = $encoding
}

$sections = [ordered]@{
    feat = '✨ 新功能'; fix = '🐛 问题修复'; perf = '⚡️ 性能优化'
    refactor = '♻️ 代码重构'; style = '🎨 样式调整'; docs = '📝 文档'
    test = '✅ 测试'; upgrade = '⬆️ 依赖升级'; chore = '🔧 工程维护'; other = '其他变更'
}
$changes = @{}
foreach ($commit in $commits) {
    $hash, $subject = $commit -split "`t", 2
    $type = 'other'
    if ($subject -match '^(?:(\S+)\s+)?([a-z]+)(?:\([^)]+\))?!?:\s*(.+)$' -and $sections.Contains($Matches[2])) {
        $type = $Matches[2]
        if ($type -eq 'chore' -and $Matches[1] -like '⬆*') { $type = 'upgrade' }
        $subject = $Matches[3]
    }
    if (-not $changes.ContainsKey($type)) { $changes[$type] = [Collections.Generic.List[string]]::new() }
    $changes[$type].Add(('- `{0}` {1}' -f $hash.Substring(0, 7), $subject))
}

$server = $env:GITHUB_SERVER_URL ? $env:GITHUB_SERVER_URL.TrimEnd('/') : 'https://github.com'
$repo = $env:GITHUB_REPOSITORY ? $env:GITHUB_REPOSITORY : 'weijianxian/oh-mi-hyper-connect'
$asset = "$server/$repo/releases/download/v$Version/OhMyHyperConnect-v$Version-win-x64"
$notes = @(
    "## Oh My Hyper Connect v$Version（构建号 $BuildNumber）"
    ''
    "[Windows x64 安装版（MSI）](${asset}-installer.msi) · [便携版 ZIP](${asset}-portable.zip)"
    ''
    '使用便携版时，请先完整解压压缩包，再运行 `OhMyHyperConnect.exe`。'
    foreach ($type in $sections.Keys) {
        if ($changes[$type]) { ''; "### $($sections[$type])"; ''; $changes[$type] }
    }
    if (-not $commits) { ''; '暂无新提交。' }
)

$file = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
[void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($file))
Set-Content -LiteralPath $file -Value $notes -Encoding utf8NoBOM
