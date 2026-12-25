param(
    [Parameter(Mandatory)][string]$PublishDir
)

$ErrorActionPreference = 'Stop'
$app = 'OhMyHyperConnect'

$requiredFiles = @(
    "$app.exe", "$app.dll", "$app.Core.dll", "$app.Transfer.dll"
    "$app.deps.json", "$app.runtimeconfig.json", "$app.pri"
    'coreclr.dll', 'hostfxr.dll', 'hostpolicy.dll', 'System.Private.CoreLib.dll'
    'Microsoft.WindowsAppRuntime.dll', 'Microsoft.UI.Xaml.dll', 'Microsoft.WinUI.dll'
    'Microsoft.UI.Xaml.Controls.dll', 'Microsoft.Windows.SDK.NET.dll', 'WinRT.Runtime.dll'
    'Microsoft.WindowsAppRuntime.pri', 'Microsoft.UI.pri', 'Microsoft.UI.Xaml.Controls.pri'
    'App.xbf', 'MainWindow.xbf', 'FileListResources.xbf'
    'Dialogs\ReceiveDialog.xbf', 'Dialogs\SignInDialog.xbf'
    'Assets\AppIcon.ico', 'Assets\AppIcon.png'
    'Protocol\LICENSE.hyperclix.txt', 'Protocol\LICENSE.nekodrop.txt'
)

foreach ($relativePath in $requiredFiles) {
    $file = [IO.FileInfo]::new((Join-Path $PublishDir $relativePath))
    if (-not $file.Exists -or $file.Length -eq 0) {
        throw "发布包文件缺失或为空：$relativePath"
    }
}

$configPath = Join-Path $PublishDir "$app.runtimeconfig.json"
$runtime = (Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json).runtimeOptions
if ($runtime.framework -or $runtime.frameworks -or
    $runtime.includedFrameworks.name -notcontains 'Microsoft.NETCore.App') {
    throw '发布包未自包含 .NET 运行时。'
}
