$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $PSScriptRoot
$distDir = Join-Path $root "dist"
$installerOutDir = Join-Path $root "installer"
$srcFile = Join-Path $root "src\NeInstaller\Program.cs"
$iconFile = Join-Path $root "src\NeMonitor\Assets\ne.ico"
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

if (-not (Test-Path $csc)) {
    throw "csc.exe not found at $csc"
}

New-Item -ItemType Directory -Force -Path $installerOutDir | Out-Null

$tempZip = Join-Path $env:TEMP ("ne_payload_" + [Guid]::NewGuid().ToString("N") + ".zip")
$stageDir = Join-Path $env:TEMP ("ne_stage_" + [Guid]::NewGuid().ToString("N"))

try {
    New-Item -ItemType Directory -Force -Path $stageDir | Out-Null

    $payloadFiles = @("Ne.exe", "Ne.dll", "Ne.deps.json", "Ne.runtimeconfig.json")
    foreach ($name in $payloadFiles) {
        $src = Join-Path $distDir $name
        if (-not (Test-Path $src)) {
            throw "Missing required payload file: $src"
        }
        Copy-Item -Path $src -Destination (Join-Path $stageDir $name) -Force
    }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    if (Test-Path $tempZip) { Remove-Item $tempZip -Force }
    [System.IO.Compression.ZipFile]::CreateFromDirectory($stageDir, $tempZip, [System.IO.Compression.CompressionLevel]::Optimal, $false)
    $outExe = Join-Path $installerOutDir "NeSetup.exe"

    & $csc /nologo /target:winexe /optimize+ `
        "/win32icon:$iconFile" `
        "/resource:$tempZip,NeSetup.payload.zip" `
        "/out:$outExe" `
        /r:System.Windows.Forms.dll `
        /r:System.Drawing.dll `
        /r:System.IO.Compression.dll `
        /r:System.IO.Compression.FileSystem.dll `
        "$srcFile"

    if ($LASTEXITCODE -ne 0) {
        throw "csc.exe failed with exit code $LASTEXITCODE"
    }

    $info = Get-Item $outExe
    Write-Output "Built installer: $($info.FullName) ($($info.Length) bytes)"
}
finally {
    if (Test-Path $tempZip) { Remove-Item $tempZip -Force -ErrorAction SilentlyContinue }
    if (Test-Path $stageDir) { Remove-Item $stageDir -Recurse -Force -ErrorAction SilentlyContinue }
}
