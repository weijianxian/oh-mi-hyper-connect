$ErrorActionPreference = 'Stop'
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw '安装和卸载验证只在 GitHub 托管的临时 Windows 环境运行。'
}

$msi = (Get-Item 'artifacts/OhMyHyperConnect-*-installer.msi').FullName
$portable = (Get-Item 'artifacts/OhMyHyperConnect-*-portable.zip').FullName
$installDir = Join-Path $env:LOCALAPPDATA 'Programs\Oh My Hyper Connect'
$shortcut = Join-Path ([Environment]::GetFolderPath('Programs')) 'Oh My Hyper Connect.lnk'
$unpacked = Join-Path $env:RUNNER_TEMP 'portable'
[IO.Compression.ZipFile]::ExtractToDirectory($portable, $unpacked)

function Invoke-Installer([string]$action) {
    $process = Start-Process msiexec.exe -ArgumentList "$action `"$msi`" /qn /norestart" `
        -WindowStyle Hidden -PassThru -Wait
    if ($process.ExitCode -ne 0) {
        throw "msiexec $action 失败，退出码 $($process.ExitCode)"
    }
}

function Get-Manifest([string]$directory) {
    Get-ChildItem -LiteralPath $directory -File -Recurse | ForEach-Object {
        $path = [IO.Path]::GetRelativePath($directory, $_.FullName)
        "$path $((Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash)"
    }
}

Invoke-Installer '/i'
try {
    if (-not (Test-Path -LiteralPath $shortcut)) { throw '缺少开始菜单快捷方式。' }
    $files = Get-Manifest $unpacked
    $differences = Compare-Object $files (Get-Manifest $installDir)
    if ($differences) {
        $differences | Format-Table -AutoSize
        throw 'MSI 安装结果与便携 ZIP 的文件或内容不一致。'
    }
    Write-Host "已核对 $($files.Count) 个文件的路径和 SHA-256。"
} finally {
    Invoke-Installer '/x'
}
if ((Test-Path -LiteralPath $installDir) -or (Test-Path -LiteralPath $shortcut)) {
    throw '卸载后仍存在程序目录或开始菜单快捷方式。'
}
