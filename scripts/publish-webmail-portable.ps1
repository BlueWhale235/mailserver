[CmdletBinding()]
param(
    [ValidateSet("win-x64", "linux-x64", "linux-arm64")]
    [string[]]$Runtime = @(),
    [string]$Output = "builds/publish/webmail",
    [switch]$SkipWebmailBuild
)

$ErrorActionPreference = "Stop"
$root = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot ".."))
$project = Join-Path $root "webmail_src/Webmail.Gateway.csproj"

if ($Runtime.Count -eq 0) {
    $architecture = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
    if (($IsWindows -or $env:OS -eq "Windows_NT") -and $architecture -eq "x64") {
        $Runtime = @("win-x64")
    } elseif ($IsLinux -and $architecture -in @("x64", "arm64")) {
        $Runtime = @("linux-$architecture")
    } else {
        throw "Pass -Runtime win-x64, linux-x64, or linux-arm64 for cross-platform publishing."
    }
}

$outputPath = if ([System.IO.Path]::IsPathRooted($Output)) { $Output } else { Join-Path $root $Output }
$outputRoot = [System.IO.Directory]::CreateDirectory($outputPath).FullName
$outputRoot = (Resolve-Path -LiteralPath $outputRoot).ProviderPath
$frontend = Join-Path $root "webmail_src/frontend"
$frontendOutput = Join-Path $frontend "dist-gateway"
if (-not $SkipWebmailBuild) {
    # Keep npm ci away from node_modules used by a running development preview.
    $frontendStage = [System.IO.Directory]::CreateTempSubdirectory("webmail-build-")
    try {
        foreach ($entry in @("package.json", "package-lock.json", "vite.config.js", "index.html", "src", "public")) {
            Copy-Item -LiteralPath (Join-Path $frontend $entry) -Destination $frontendStage.FullName -Recurse
        }
        & npm --prefix $frontendStage.FullName ci
        if ($LASTEXITCODE -ne 0) { throw "Webmail frontend dependency installation failed." }
        & npm --prefix $frontendStage.FullName run build -- --mode gateway --base /app/ --outDir $frontendOutput --emptyOutDir
        if ($LASTEXITCODE -ne 0) { throw "Webmail frontend build failed." }
    }
    finally {
        $resolvedFrontendStage = (Resolve-Path -LiteralPath $frontendStage.FullName).ProviderPath
        if ($resolvedFrontendStage -eq $frontendStage.FullName -and $frontendStage.Name.StartsWith("webmail-build-") -and
            -not ((Get-Item -LiteralPath $resolvedFrontendStage -Force).Attributes -band [System.IO.FileAttributes]::ReparsePoint)) {
            Remove-Item -LiteralPath $resolvedFrontendStage -Recurse -Force
        }
    }
}
if (-not (Test-Path -LiteralPath (Join-Path $frontendOutput "index.html") -PathType Leaf)) {
    throw "Webmail gateway frontend build output was not found."
}
foreach ($rid in ($Runtime | ForEach-Object { $_.ToLowerInvariant() } | Select-Object -Unique)) {
    $target = Join-Path $outputRoot $rid
    if (Test-Path -LiteralPath $target -PathType Leaf) {
        throw "Publish target '$target' is a file."
    }

    $runId = [guid]::NewGuid().ToString("N")
    $staging = Join-Path $outputRoot ".$rid-$runId.staging"
    $previous = Join-Path $outputRoot "$rid.previous-$runId"
    $null = [System.IO.Directory]::CreateDirectory($staging)
    try {
        $publishArgs = @(
            "publish", $project,
            "-c", "Release", "-r", $rid, "--self-contained", "false", "--nologo",
            "-p:PublishSingleFile=true", "-p:IncludeNativeLibrariesForSelfExtract=true",
            "-p:DebugType=None", "-p:DebugSymbols=false",
            "-o", $staging
        )
        $publishArgs += "-p:SkipWebmailBuild=true"
        & dotnet @publishArgs
        if ($LASTEXITCODE -ne 0) {
            throw "Webmail publish for '$rid' failed with exit code $LASTEXITCODE."
        }
        $appRoot = Join-Path $staging "wwwroot/app"
        $null = [System.IO.Directory]::CreateDirectory($appRoot)
        Get-ChildItem -LiteralPath $frontendOutput | Where-Object { $_.Name -ne "demo-attachments" } |
            Copy-Item -Destination $appRoot -Recurse

        $executable = if ($rid.StartsWith("win-")) { "Webmail.Gateway.exe" } else { "Webmail.Gateway" }
        foreach ($file in @($executable, "appsettings.json", "mailserver.webmail.example.json", "wwwroot/app/index.html")) {
            if (-not (Test-Path -LiteralPath (Join-Path $staging $file) -PathType Leaf)) {
                throw "The '$rid' publish output is missing '$file'."
            }
        }

        if (Test-Path -LiteralPath $target -PathType Container) {
            [System.IO.Directory]::Move($target, $previous)
        }
        try {
            [System.IO.Directory]::Move($staging, $target)
        }
        catch {
            if ((Test-Path -LiteralPath $previous -PathType Container) -and -not (Test-Path -LiteralPath $target)) {
                [System.IO.Directory]::Move($previous, $target)
            }
            throw
        }

        Write-Host "Webmail package: $target"
        if (Test-Path -LiteralPath $previous -PathType Container) {
            Write-Host "Previous package: $previous"
        }
    }
    finally {
        $stageItem = Get-Item -LiteralPath $staging -Force -ErrorAction SilentlyContinue
        if ($stageItem -and -not ($stageItem.Attributes -band [System.IO.FileAttributes]::ReparsePoint)) {
            $resolvedStage = (Resolve-Path -LiteralPath $staging).ProviderPath
            if (([System.IO.Path]::GetDirectoryName($resolvedStage) -eq $outputRoot) -and
                ([System.IO.Path]::GetFileName($resolvedStage) -eq ".$rid-$runId.staging")) {
                Remove-Item -LiteralPath $resolvedStage -Recurse -Force
            }
        }
    }
}
