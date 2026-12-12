<#
.SYNOPSIS
    发布 LumineDesk 的单文件包。GitHub Actions 的打包工作流和本地打包都用这个脚本。

.DESCRIPTION
    两种包都是 win-x64 单文件 LumineDesk.exe，旁边是内置提示词目录 prompts\：
      self-contained       自带 .NET 10 运行时，目标机器不需要安装 .NET；单文件内容压缩。
      framework-dependent  不带运行时，目标机器需要安装 .NET 10 桌面运行时（Microsoft.WindowsDesktop.App 10）。
    本地裁剪编译的 OpenCV 原生库打进单文件，首次运行时解压到 %TEMP%\.net\LumineDesk\。
    原生依赖说明位于 ThirdParty\OpenCV\ 和 ThirdParty\TurboJpeg\。
    Windows SDK 的 WinRT 投影（Microsoft.Windows.SDK.NET.dll，约 25 MB）发布时只保留用到的部分（约 0.1 MB），
    其他程序集不裁剪（见 LumineDesk.App.csproj）。ILLink 只支持自带运行时的发布，所以先发布 self-contained 并导出
    裁剪后的投影，framework-dependent 用它替换；只打 framework-dependent 包时也会先在临时目录发布一次 self-contained。
    不使用 IncludeAllContentForSelfExtract：它会让 AppContext.BaseDirectory 指向解压目录，
    而程序的 User\、log\、execution_data\ 都以 exe 所在目录为根（见设计文档 5.8）。

.PARAMETER Version
    版本号，例如 1.2.0 或 1.2.0-beta.1。

.PARAMETER Flavor
    要打的包：all（默认）、self-contained、framework-dependent。

.PARAMETER NoTrim
    不裁剪 Windows SDK 投影（回退用：裁剪后若出现运行时问题，用它打出与以前相同的完整包）。

.PARAMETER Output
    输出目录，每种包放在其下的同名子目录中。默认是仓库根目录下的 artifacts\。
#>
param(
    [string] $Version = '0.0.0-local',
    [ValidateSet('all', 'self-contained', 'framework-dependent')]
    [string] $Flavor = 'all',
    [string] $Output = (Join-Path $PSScriptRoot '..\artifacts'),
    [switch] $NoTrim
)

$ErrorActionPreference = 'Stop'

if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') {
    throw "版本号格式不对：'$Version'，应为 1.2.3 或 1.2.3-后缀"
}

$project = Join-Path $PSScriptRoot '..\src\LumineDesk.App\LumineDesk.App.csproj'
$nativeDirectory = Join-Path $PSScriptRoot '..\native\LumineDesk.OpenCv\runtimes\win-x64\native'
if (-not (Test-Path -LiteralPath (Join-Path $nativeDirectory 'LumineDesk.OpenCv.dll'))) {
    throw '缺少本地裁剪版 OpenCV，请先运行 build\build-opencv.ps1。'
}
$flavors = if ($Flavor -eq 'all') { @('self-contained', 'framework-dependent') } else { @($Flavor) }

# 两种包共用的参数：单文件、原生库打进单文件、PDB 嵌入 exe（日志里的异常带行号）、只保留中文资源
$common = @(
    '-c', 'Release',
    '-r', 'win-x64',
    '-nologo',
    '-p:PublishSingleFile=true',
    '-p:IncludeNativeLibrariesForSelfExtract=true',
    '-p:DebugType=embedded',
    '-p:SatelliteResourceLanguages=zh-Hans',
    "-p:Version=$Version"
)
if ($NoTrim) {
    $common += '-p:TrimWindowsSdkProjection=false'
}

# 裁剪后的投影：self-contained 发布时导出，framework-dependent 发布时使用
$scratch = Join-Path ([System.IO.Path]::GetTempPath()) ("LumineDesk-publish-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $scratch | Out-Null
$projection = Join-Path $scratch 'Microsoft.Windows.SDK.NET.dll'

try {
    if (-not $NoTrim -and $flavors -notcontains 'self-contained') {
        Write-Host "==> 发布 self-contained 到临时目录，取得裁剪后的投影"
        dotnet publish $project @common --self-contained true "-p:ExportTrimmedWindowsSdkProjection=$projection" -o (Join-Path $scratch 'self-contained')
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet publish 失败（取得裁剪后的投影），退出码 $LASTEXITCODE"
        }
    }

    foreach ($name in $flavors) {
        $target = Join-Path $Output $name
        if (Test-Path $target) {
            # 删除已有发布目录前确认最终路径仍在调用方指定的输出根目录内。
            $resolvedTarget = (Resolve-Path -LiteralPath $target).Path
            $outputRoot = [IO.Path]::GetFullPath($Output).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
            if (-not $resolvedTarget.StartsWith($outputRoot, [StringComparison]::OrdinalIgnoreCase)) {
                throw "发布目录超出输出根目录，拒绝删除：$resolvedTarget"
            }
            Remove-Item -LiteralPath $resolvedTarget -Recurse -Force
        }

        $extra = if ($name -eq 'self-contained') {
            @('--self-contained', 'true', '-p:EnableCompressionInSingleFile=true')
        } else {
            @('--self-contained', 'false')
        }
        if (-not $NoTrim) {
            $extra += if ($name -eq 'self-contained') { "-p:ExportTrimmedWindowsSdkProjection=$projection" } else { "-p:TrimmedWindowsSdkProjection=$projection" }
        }

        Write-Host "==> 发布 $name -> $target"
        dotnet publish $project @common @extra -o $target
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet publish 失败（$name），退出码 $LASTEXITCODE"
        }

        # 单文件发布后，exe 旁边只应有 prompts\ 等内容文件；出现 dll 说明有原生库没打进单文件
        $loose = Get-ChildItem $target -File | Where-Object { $_.Name -ne 'LumineDesk.exe' -and $_.Extension -in '.dll', '.exe' }
        if ($loose) {
            throw "单文件包里有散落的程序文件：$($loose.Name -join ', ')"
        }
        if (-not (Test-Path (Join-Path $target 'prompts'))) {
            throw "发布结果缺少 prompts 目录：$target"
        }
        # 构建清单与全部原生依赖许可证必须一起分发。
        foreach ($notice in Get-ChildItem -LiteralPath $nativeDirectory -File | Where-Object { $_.Extension -in '.txt', '.json' }) {
            if (-not (Test-Path -LiteralPath (Join-Path $target "ThirdParty/OpenCV/$($notice.Name)"))) {
                throw "发布结果缺少 OpenCV 许可证或构建清单：$($notice.Name)"
            }
        }
        foreach ($notice in 'LICENSE.md', 'README.ijg', 'README.md') {
            if (-not (Test-Path -LiteralPath (Join-Path $target "ThirdParty/TurboJpeg/$notice"))) {
                throw "发布结果缺少 TurboJPEG 许可说明：$notice"
            }
        }
    }
}
finally {
    # 临时目录仅由本脚本创建，解析后再次确认没有越出系统临时目录。
    $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
    $scratchPath = (Resolve-Path -LiteralPath $scratch).Path
    if ($scratchPath.StartsWith($tempRoot, [StringComparison]::OrdinalIgnoreCase)) {
        Remove-Item -LiteralPath $scratchPath -Recurse -Force -ErrorAction SilentlyContinue
    }
}
