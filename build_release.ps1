$ErrorActionPreference = "Stop"

$Root = "d:\HopeDiff"
$Csproj = Join-Path $Root "ApexCoachNative\ApexCoach.csproj"
$Dist = Join-Path $Root "dist"
$Staging = Join-Path $Dist "staging"
$AppStage = Join-Path $Staging "HopeDiff"
$PortableZip = Join-Path $Dist "HopeDiff-v2.0-Portable-win-x64.zip"
$PayloadZip = Join-Path $Staging "HopeDiffPayload.zip"
$SetupExe = Join-Path $Dist "HopeDiff-v2.0-Setup.exe"
$InstallerSrc = Join-Path $Root "HopeDiffInstaller\Program.cs"
$Csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

Write-Host "==> 1. Cleaning dist/staging..."
if (Test-Path $Staging) { Remove-Item $Staging -Recurse -Force }
New-Item -ItemType Directory -Path $AppStage -Force | Out-Null
New-Item -ItemType Directory -Path $Dist -Force | Out-Null

Write-Host "==> 2. Building standard Release (dev/local launcher)..."
dotnet build $Csproj -c Release --nologo | Out-Host

Write-Host "==> 3. Publishing self-contained win-x64 build..."
dotnet publish $Csproj -c Release -r win-x64 --self-contained true -p:DebugType=None -p:DebugSymbols=false -o $AppStage --nologo | Out-Host

Write-Host "==> 4. Seeding clean DataDragon cache (no user settings/logs)..."
$SrcCache = Join-Path $Root "data_cache"
$DstCache = Join-Path $AppStage "data_cache"
New-Item -ItemType Directory -Path $DstCache -Force | Out-Null
if (Test-Path $SrcCache) {
    Get-ChildItem $SrcCache -File | Where-Object {
        $_.Name -match '^(versions\.json|latest_version\.txt|meta_snapshot\.json|(champion|item|runes|summoner)_.*\.json)$'
    } | ForEach-Object {
        Copy-Item $_.FullName -Destination (Join-Path $DstCache $_.Name) -Force
    }
}

if (Test-Path (Join-Path $Root "README.md")) {
    Copy-Item (Join-Path $Root "README.md") -Destination (Join-Path $AppStage "README.md") -Force
}

Write-Host "==> 5. Creating Portable ZIP & Installer Payload..."
Add-Type -AssemblyName System.IO.Compression.FileSystem
if (Test-Path $PortableZip) { Remove-Item $PortableZip -Force }
if (Test-Path $PayloadZip) { Remove-Item $PayloadZip -Force }

# Portable ZIP contains HopeDiff\ folder at root so Extract Here stays tidy
[System.IO.Compression.ZipFile]::CreateFromDirectory($Staging, $PortableZip, [System.IO.Compression.CompressionLevel]::Optimal, $false)

# Installer payload contains contents directly so SetupForm extracts straight into installDir
[System.IO.Compression.ZipFile]::CreateFromDirectory($AppStage, $PayloadZip, [System.IO.Compression.CompressionLevel]::Optimal, $false)

Write-Host "==> 6. Compiling HopeDiff-v2.0-Setup.exe..."
if (Test-Path $SetupExe) { Remove-Item $SetupExe -Force }
& $Csc /nologo /optimize+ /target:winexe /platform:x64 `
    /out:$SetupExe `
    /reference:System.Windows.Forms.dll `
    /reference:System.Drawing.dll `
    /reference:System.IO.Compression.dll `
    /reference:System.IO.Compression.FileSystem.dll `
    /resource:"$PayloadZip,HopeDiffPayload.zip" `
    $InstallerSrc | Out-Host

if ($LASTEXITCODE -ne 0 -or -not (Test-Path $SetupExe)) {
    throw "csc.exe failed to build $SetupExe"
}

Remove-Item $Staging -Recurse -Force

Write-Host ""
Write-Host "Build Complete:"
Get-Item $SetupExe, $PortableZip | Select-Object FullName, @{N="SizeMB";E={[math]::Round($_.Length / 1MB, 2)}} | Format-Table -AutoSize
