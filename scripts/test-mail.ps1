#Requires -Version 7.0
param([switch]$WslDocker)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$root = Split-Path $PSScriptRoot
$run = 'mailserver-' + [guid]::NewGuid().ToString('N')
$out = Join-Path $root "artifacts/acceptance/$run"
New-Item -ItemType Directory -Path $out | Out-Null
$previous = $env:MAILSERVER_TEST_MYSQL_CONNECTION
$previousCompletion = $env:MAILSERVER_TEST_MYSQL_COMPLETION_CONNECTION
$container = $null
$waiter = $null
$issues = [System.Collections.Generic.List[string]]::new()
function Invoke-TestDocker {
    if ($WslDocker) { wsl.exe -u root --exec docker @args }
    else { docker @args }
}
function Invoke-RegressionStep([string]$Name, [scriptblock]$Action) {
    try {
        & $Action 2>&1 | Tee-Object -FilePath "$out/$Name.log" | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "exit $LASTEXITCODE" }
    } catch { $issues.Add("$Name - $_") }
}
Push-Location $root
try {
    Invoke-RegressionStep Solution { dotnet build MailServer.slnx -c Release }
    Invoke-RegressionStep Editor {
        npm --prefix webmail_src/frontend ci --no-audit --no-fund
        if ($LASTEXITCODE) { throw 'Editor dependency installation failed' }
        npm --prefix webmail_src/frontend run build
    }
    Invoke-RegressionStep Webmail { dotnet build webmail_src/Webmail.Gateway.csproj -c Release }
    if (!$issues.Count) {
        Invoke-RegressionStep Browser {
            npm --prefix tests/Webmail ci --ignore-scripts --no-audit --no-fund
            if ($LASTEXITCODE) { throw 'Browser dependency installation failed' }
            node tests/Webmail/browser.cjs $out
        }
        $browserLog = Get-Content "$out/Browser.log"
        foreach ($scenario in @('COLORED FLAGS','YELLOW STAR AND STANDALONE PALETTE','HTML','DRAFT',
            'C07 ICS FORWARD','MOBILE','ACCOUNT PAGES AND RULE DELIVERY','MEETING CANCEL DIALOG',
            'FOLDER DELETE TO INBOX','V01 VCARD PREVIEW AND DOWNLOAD','SCHEDULE PRIORITY RECEIPT','CONTEXT PURGE AND DRAFT DELETE')) {
            if ($browserLog -notcontains "$scenario PASS") { $issues.Add("Browser missing scenario - $scenario") }
        }
    } else { $issues.Add('Browser blocked by build failure') }
    $manifests = Get-ChildItem "$root/builds/bin/MailServer.*/release/*.deps.json", "$root/builds/bin/Webmail.Gateway/release/*.deps.json"
    if (!$manifests -or ($manifests | Select-String -SimpleMatch '"AWSSDK.' -List)) {
        $issues.Add('Release dependency check failed')
    }
    Invoke-RegressionStep Admin {
        npm --prefix src/MailServer.Admin test -- --reporter=json "--outputFile=$out/admin.json"
    }
    $env:MAILSERVER_TEST_MYSQL_CONNECTION = $null
    $env:MAILSERVER_TEST_MYSQL_COMPLETION_CONNECTION = $null
    try {
        $password = [guid]::NewGuid().ToString('N')
        $container = Invoke-TestDocker run -d --name $run -p 127.0.0.1::3306 -e "MYSQL_ROOT_PASSWORD=$password" -e MYSQL_DATABASE=mailserver_acceptance mysql:8.4
        if ($LASTEXITCODE -ne 0 -or !$container) { throw 'MySQL container failed to start' }
        if ($WslDocker) {
            # Keep WSL active while the Windows test host uses the forwarded port.
            $waiter = Start-Process wsl.exe -ArgumentList '-u','root','--exec','docker','wait',$run -WindowStyle Hidden -PassThru
        }
        $port = [int](((Invoke-TestDocker port $run 3306/tcp) -split ':')[-1])
        $ready = $false
        for ($n = 0; $n -lt 60; $n++) {
            Invoke-TestDocker exec $run mysqladmin ping --protocol=tcp -h 127.0.0.1 --silent | Out-Null
            if ($LASTEXITCODE -eq 0) { $ready = $true; break }
            Start-Sleep -Seconds 2
        }
        if (!$ready -or !$port) { throw 'MySQL startup timeout' }
        $env:MAILSERVER_TEST_MYSQL_CONNECTION = "Server=127.0.0.1;Port=$port;Database=mailserver_acceptance;User ID=root;Password=$password;SslMode=Required"
        # The contention suite mutates global rule versions. Keep the worker fixture isolated.
        $env:MAILSERVER_TEST_MYSQL_COMPLETION_CONNECTION = $env:MAILSERVER_TEST_MYSQL_CONNECTION.Replace('Database=mailserver_acceptance;', 'Database=mailserver_acceptance_completion;')
    } catch { $issues.Add("MySQL - $_") }
    if (!$issues.Where({ $_ -like 'Solution -*' }).Count) {
        Invoke-RegressionStep Backend {
            dotnet test tests/MailServer.Tests/MailServer.Tests.csproj -c Release --no-build --filter 'FullyQualifiedName!~Benchmark' --results-directory $out --logger 'trx;LogFileName=backend.trx'
        }
    }
} finally {
    $env:MAILSERVER_TEST_MYSQL_CONNECTION = $previous
    $env:MAILSERVER_TEST_MYSQL_COMPLETION_CONNECTION = $previousCompletion
    Pop-Location
    if ($container) {
        Invoke-TestDocker rm -fv $run | Out-Null
        if ($LASTEXITCODE -ne 0) { $issues.Add("Cleanup failed for $run") }
        if ($waiter -and !$waiter.WaitForExit(10000)) { $issues.Add('WSL container waiter did not exit') }
    }
}
try {
    $trx = [xml](Get-Content "$out/backend.trx" -Raw)
    $cases = $trx.TestRun.Results.UnitTestResult
    $required = Select-String -Path "$root/docs/mail-acceptance.md" -Pattern '^\| ([A-Z]\d\d) \|' |
        ForEach-Object { $_.Matches[0].Groups[1].Value }
    if (!$required.Count) { $issues.Add("No required feature IDs found") }
    $coverage = foreach ($id in $required) {
        $matchesForId = @($cases | Where-Object { $_.testName -match "[._]$($id)_" })
        if (!$matchesForId.Count -or ($matchesForId | Where-Object outcome -ne 'Passed')) { $issues.Add("$id incomplete") }
        [pscustomobject]@{ Id = $id; Tests = @($matchesForId.testName); Passed = @($matchesForId | Where-Object outcome -eq 'Passed').Count }
    }
    $coverage | ConvertTo-Json -Depth 4 | Set-Content "$out/features.json"
    $backend = $trx.TestRun.ResultSummary.Counters
    if ([int]$backend.total -lt 1 -or $backend.passed -ne $backend.total) { $issues.Add('Backend incomplete') }
    $admin = Get-Content "$out/admin.json" -Raw | ConvertFrom-Json
    if ($admin.numTotalTests -lt 1 -or $admin.numPassedTests -ne $admin.numTotalTests) { $issues.Add('Admin incomplete') }
} catch { $issues.Add("Missing or invalid test report - $_") }
$summary = [ordered]@{
    WebmailBrowser = if ($issues.Where({ $_ -like 'Browser*' }).Count) { 'Failed' } else { 'Passed' }
    Features = $coverage.Count
    Backend = "$($backend.passed)/$($backend.total)"
    Admin = "$($admin.numPassedTests)/$($admin.numTotalTests)"
    Issues = $issues
    Reports = $out
}
$summary | ConvertTo-Json | Tee-Object -FilePath "$out/summary.json"
if ($issues.Count) { exit 1 }
