$ErrorActionPreference = 'Stop'
Push-Location (Split-Path -Parent $PSScriptRoot)
try {
    $project = '.\src\FlyBox\FlyBox.csproj'
    $version = ([xml](Get-Content -LiteralPath $project -Raw -Encoding UTF8)).Project.PropertyGroup.Version
    $name = "FlyBox-$version-win-x64"
    $wix = '.\.check\tools\wix.exe'
    if (-not (Test-Path -LiteralPath $wix)) {
        dotnet tool install wix --version 5.0.2 --tool-path .\.check\tools --source https://api.nuget.org/v3/index.json
        if ($LASTEXITCODE) { throw 'WiX 工具安装失败' }
    }

    dotnet publish $project -c Release -r win-x64 --self-contained true -o .\.check\publish-x64 `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true
    if ($LASTEXITCODE) { throw 'FlyBox 发布失败' }

    # 先校验临时文件，避免构建失败时覆盖可用的安装包。
    $msi = ".\.check\wix\$name.msi"
    & $wix build -arch x64 -d "Version=$version" -o $msi .\installer\FlyBox.wxs
    if ($LASTEXITCODE) { throw '安装包编译失败' }
    & $wix msi validate $msi
    if ($LASTEXITCODE) { throw '安装包校验失败' }
    New-Item -ItemType Directory -Force -Path .\dist | Out-Null
    Copy-Item -LiteralPath $msi -Destination .\dist -PassThru
}
finally {
    Pop-Location
}
