#Requires -Version 7.2
param([Parameter(Mandatory)][string]$Version,[Parameter(Mandatory)][string]$Published,
      [Parameter(Mandatory)][string]$Output)
$ErrorActionPreference='Stop'
if($Version -cnotmatch '^(0|[1-9][0-9]{0,3})\.(0|[1-9][0-9]{0,3})\.(0|[1-9][0-9]{0,3})$'){throw 'Expected major.minor.patch'}
$root=(Resolve-Path -LiteralPath $Published).Path
if((Split-Path $root -Leaf) -cne 'FlyBox'){throw 'Publish into a clean FlyBox directory'}
if((Get-Item "$root/FlyBox.dll").VersionInfo.FileVersion -ne "$Version.0"){throw 'Build version mismatch'}
if(!$env:FLYBOX_RELEASE_KEY){throw 'Missing signing key'}
$files=[ordered]@{}
foreach($file in Get-ChildItem -LiteralPath $root -Recurse -File -Force | Sort-Object FullName) {
    $name=[IO.Path]::GetRelativePath($root,$file.FullName).Replace('\','/')
    if($name -cnotmatch '^(FlyBox\.(exe|deps\.json|runtimeconfig\.json)|README\.md|(?:(?:amd64|x86|arm64)/)?[a-zA-Z0-9._-]+\.dll)$'){throw "Unexpected file $name"}
    $files[$name]=(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
}
$payload=[Text.Encoding]::UTF8.GetBytes((ConvertTo-Json -Depth 4 -Compress -InputObject ([ordered]@{
    Product="FlyBox-win-x64";Version=$Version;Files=$files
})))
$key=[Security.Cryptography.ECDsa]::Create()
try {
    $key.ImportPkcs8PrivateKey([Convert]::FromBase64String($env:FLYBOX_RELEASE_KEY),[ref]$null)
    $signature=$key.SignData($payload,[Security.Cryptography.HashAlgorithmName]::SHA256)
} finally { $key.Dispose() }
[IO.File]::WriteAllText("$root/FlyBox.update.json", (ConvertTo-Json -Compress -InputObject @{
    Payload=[Convert]::ToBase64String($payload);Signature=[Convert]::ToBase64String($signature)
}))
[IO.Compression.ZipFile]::CreateFromDirectory($root,[IO.Path]::GetFullPath($Output),[IO.Compression.CompressionLevel]::Optimal,$true)
$zip=Get-Item -LiteralPath $Output
$release=[Text.Encoding]::UTF8.GetBytes((ConvertTo-Json -Compress -InputObject ([ordered]@{
    Product="FlyBox-win-x64";Version=$Version;Size=$zip.Length;Digest="sha256:"+ (Get-FileHash -LiteralPath $Output).Hash
})))
$key=[Security.Cryptography.ECDsa]::Create()
try {
    $key.ImportPkcs8PrivateKey([Convert]::FromBase64String($env:FLYBOX_RELEASE_KEY),[ref]$null)
    $signature=$key.SignData($release,[Security.Cryptography.HashAlgorithmName]::SHA256)
} finally { $key.Dispose() }
[IO.File]::WriteAllText((Join-Path $zip.DirectoryName 'FlyBox-release.json'),(ConvertTo-Json -Compress -InputObject @{
    Payload=[Convert]::ToBase64String($release);Signature=[Convert]::ToBase64String($signature)
}))
Get-FileHash -LiteralPath $Output
