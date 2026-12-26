param(
    [Parameter(Mandatory)][string]$PublishDir
)

$ErrorActionPreference = 'Stop'
$app = 'OhMyHyperConnect'

$requiredFiles = @(
    "$app.exe", "$app.dll", "$app.Core.dll", "$app.Transfer.dll", "$app.Cloud.dll"
    "$app.deps.json", "$app.runtimeconfig.json", "$app.pri"
    'coreclr.dll', 'hostfxr.dll', 'hostpolicy.dll', 'System.Private.CoreLib.dll'
    'Microsoft.WindowsAppRuntime.dll', 'Microsoft.UI.Xaml.dll', 'Microsoft.WinUI.dll'
    'Microsoft.UI.Xaml.Controls.dll', 'Microsoft.Windows.SDK.NET.dll', 'WinRT.Runtime.dll'
    'Microsoft.WindowsAppRuntime.pri', 'Microsoft.UI.pri', 'Microsoft.UI.Xaml.Controls.pri'
    'Assets\AppIcon.ico', 'Assets\AppIcon.png'
    'SmbReader.exe', 'SmbReader.dll', 'SmbReader.deps.json', 'SmbReader.runtimeconfig.json', 'SMBLibrary.dll'
    'Protocol\LICENSE.SMBLibrary.txt', 'Protocol\LICENSE.LGPL-3.0.txt', 'Protocol\LICENSE.GPL-3.0.txt'
    'Protocol\LICENSE.hyperclix.txt', 'Protocol\LICENSE.nekodrop.txt', 'Protocol\LICENSE.mi-hyperconnect-lite.txt'
)

foreach ($relativePath in $requiredFiles) {
    $file = [IO.FileInfo]::new((Join-Path $PublishDir $relativePath))
    if (-not $file.Exists -or $file.Length -eq 0) {
        throw "发布包文件缺失或为空：$relativePath"
    }
}

foreach ($program in $app, 'SmbReader') {
    $configPath = Join-Path $PublishDir "$program.runtimeconfig.json"
    $runtime = (Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json).runtimeOptions
    if ($runtime.framework -or $runtime.frameworks -or
        $runtime.includedFrameworks.name -notcontains 'Microsoft.NETCore.App') {
        throw "$program 未使用发布包内的 .NET 运行时。"
    }
}
