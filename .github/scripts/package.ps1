#Requires -Version 7.4

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

$project = 'src/OhMyHyperConnect/OhMyHyperConnect.csproj'
$version = dotnet msbuild $project -nologo -p:Configuration=Release -getProperty:VersionPrefix
if ($version -cnotmatch '^[0-9]+\.[0-9]+\.[0-9]+$') {
    throw "VersionPrefix 应为 X.Y.Z，当前值为 $version"
}
if ($env:GITHUB_REF_TYPE -eq 'tag' -and $env:GITHUB_REF_NAME -cne "v$version") {
    throw "版本标签 $env:GITHUB_REF_NAME 与项目版本 v$version 不一致。"
}

# 只统计 HEAD 可以到达的 main 第一父链提交，重建旧版本时构建号保持一致。
if ((git rev-parse --is-shallow-repository) -ne 'false') {
    throw '计算构建号需要完整 Git 历史。'
}
$main = 'refs/remotes/origin/main'
$total = git rev-list --first-parent --count $main
$remaining = git rev-list --first-parent --count $main --not HEAD
$buildNumber = [int]$total - [int]$remaining
if ($buildNumber -lt 1 -or $buildNumber -gt 65535) {
    throw "构建号 $buildNumber 超出 Windows 文件版本范围。"
}

$outputDir = Join-Path $PWD 'artifacts'
$publishDir = Join-Path $outputDir 'publish'
$asset = "OhMyHyperConnect-v$version-win-x64"
$fileVersion = "$version.$buildNumber"
Write-Host "正在打包 $asset，文件版本 $fileVersion"

dotnet publish $project -c Release -r win-x64 --self-contained true -o $publishDir `
    "-p:FileVersion=$fileVersion" -p:DebugType=None -p:DebugSymbols=false
& "$PSScriptRoot/check-package.ps1" -PublishDir $publishDir

$portable = Join-Path $outputDir "$asset-portable.zip"
$temporaryZip = Join-Path $outputDir ([IO.Path]::GetRandomFileName())
try {
    [IO.Compression.ZipFile]::CreateFromDirectory($publishDir, $temporaryZip)
    [IO.File]::Move($temporaryZip, $portable, $true)
}
finally {
    [IO.File]::Delete($temporaryZip)
}

dotnet build installer/windows/OhMyHyperConnect.wixproj -c Release -o $outputDir `
    "-p:AppPublishDir=$publishDir"

& "$PSScriptRoot/release-notes.ps1" -Version $version -BuildNumber $buildNumber `
    -OutputPath (Join-Path $outputDir "$asset-notes.md")
