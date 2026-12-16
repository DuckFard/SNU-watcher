# Publish the actual WPF executable and exercise only its private, offline runtime-validation entry.
# Preserves the fresh publish, marked profile and process evidence. It never launches the default app.
#Requires -Version 7.4
[CmdletBinding()]
param([string]$Dotnet = 'dotnet')
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Assert-OrdinaryDirectoryChain([string]$Path, [bool]$AllowMissing) {
    $full = [IO.Path]::GetFullPath($Path)
    $current = [IO.Path]::GetPathRoot($full)
    foreach ($part in $full.Substring($current.Length).Split([char[]]@([IO.Path]::DirectorySeparatorChar), [StringSplitOptions]::RemoveEmptyEntries)) {
        $current = Join-Path $current $part
        try { $attributes = [IO.File]::GetAttributes($current) }
        catch [IO.FileNotFoundException], [IO.DirectoryNotFoundException] {
            if ($AllowMissing) { continue }
            throw 'A required private validation directory is missing.'
        }
        if (($attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 -or ($attributes -band [IO.FileAttributes]::Directory) -eq 0) {
            throw 'Private validation directories must be ordinary directories, without reparse points.'
        }
    }
}

function Read-BoundedJson([string]$Path) {
    $file = Get-Item -LiteralPath $Path -Force
    if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 -or $file.Length -lt 1 -or $file.Length -gt 65536) {
        throw 'Private runtime JSON evidence must be an ordinary bounded file.'
    }
    $text = [IO.File]::ReadAllText($file.FullName, [Text.UTF8Encoding]::new($false, $true))
    $value = ConvertFrom-Json -InputObject $text
    if ($null -eq $value -or $value -is [Array] -or $value -isnot [PSCustomObject]) { throw 'Private runtime evidence must be one JSON object.' }
    return $value
}

function Get-RequiredField($Object, [string]$Name) {
    $matches = @($Object.PSObject.Properties | Where-Object { $_.Name -ceq $Name })
    if ($matches.Count -ne 1) { throw ('Missing exact runtime evidence field: ' + $Name) }
    return $matches[0].Value
}

function Assert-TrueField($Object, [string]$Name) {
    $value = Get-RequiredField $Object $Name
    if ($value -isnot [bool] -or !$value) { throw ('Runtime evidence is not true: ' + $Name) }
}

function Assert-IntegerField($Object, [string]$Name, [long]$Expected, [bool]$AtLeast = $false) {
    $value = Get-RequiredField $Object $Name
    if (($value -isnot [int] -and $value -isnot [long]) -or (!$AtLeast -and $value -ne $Expected) -or ($AtLeast -and $value -lt $Expected)) {
        throw ('Runtime evidence has an unexpected integer: ' + $Name)
    }
}

function Assert-PassedResult($Result, [string]$RunId) {
    Assert-IntegerField $Result 'schemaVersion' 1
    if ((Get-RequiredField $Result 'codePath') -cne 'monitor-validation' -or
        (Get-RequiredField $Result 'testStatus') -cne 'PASSED' -or
        (Get-RequiredField $Result 'code') -cne 'desktop_runtime_validation_passed' -or
        (Get-RequiredField $Result 'runId') -cne $RunId) { throw 'The runtime result does not identify this exact private validation run.' }
    foreach ($name in @('profileGuarded', 'noLiveHttp', 'noOsNotifications', 'simulatedAcceptance', 'eventAccepted',
            'baselineStable', 'reopenStable', 'workersDrained', 'ownerHandoff')) { Assert-TrueField $Result $name }
    Assert-IntegerField $Result 'httpRequests' 0
    Assert-IntegerField $Result 'nativeNotificationCalls' 0
    Assert-IntegerField $Result 'simulatedSendCount' 1 $true
}

function Assert-FailedResult($Result, [string]$RunId, [string]$Stage, [string[]]$FinishedStages) {
    Assert-IntegerField $Result 'schemaVersion' 1
    if ((Get-RequiredField $Result 'codePath') -cne 'monitor-validation' -or
        (Get-RequiredField $Result 'testStatus') -cne 'FAILED' -or
        (Get-RequiredField $Result 'code') -cne 'desktop_runtime_validation_failed' -or
        (Get-RequiredField $Result 'runId') -cne $RunId -or
        (Get-RequiredField $Result 'failedStage') -cne $Stage) { throw 'The failed runtime result does not name this run and its failed stage.' }
    foreach ($name in @('profileGuarded', 'noLiveHttp', 'noOsNotifications', 'workersDrained')) { Assert-TrueField $Result $name }
    Assert-IntegerField $Result 'httpRequests' 0
    Assert-IntegerField $Result 'nativeNotificationCalls' 0
    Assert-IntegerField $Result 'failedStageMilliseconds' 0 $true
    Assert-IntegerField $Result 'failureStopMilliseconds' 0 $true
    foreach ($name in @('exceptionType', 'innerExceptionType')) {
        $type = Get-RequiredField $Result $name
        if (($name -ceq 'exceptionType' -or $null -ne $type) -and ($type -isnot [string] -or $type -cnotmatch '^[A-Za-z_][A-Za-z0-9_.+]{0,255}$')) {
            throw ('The failed runtime result must name an exception by its type alone: ' + $name)
        }
    }
    $finished = Get-RequiredField $Result 'stageMilliseconds'
    if ($finished -isnot [PSCustomObject]) { throw 'The failed runtime result must time its finished stages.' }
    $names = @($finished.PSObject.Properties | ForEach-Object { $_.Name })
    if (($names -join ',') -cne ($FinishedStages -join ',')) { throw 'The failed runtime result has unexpected finished stages.' }
    foreach ($entry in $names) { Assert-IntegerField $finished $entry 0 $true }
}

function Get-LoggedField($Object, [string]$Name) {
    $found = @($Object.PSObject.Properties | Where-Object { $_.Name -ceq $Name })
    if ($found.Count -ne 1) { return '(missing)' }
    if ($null -eq $found[0].Value) { return '(null)' }
    return [string]$found[0].Value
}

# The private profile lives outside the uploaded artifacts. After a failed or timed-out run, copy its results into
# the artifacts and log each one's code and stage. This never throws, so the run's own failure stays the reported error.
function Save-PrivateResultEvidence([string]$ProfileRoot, [string]$Destination) {
    try {
        Assert-OrdinaryDirectoryChain $ProfileRoot $false
        $results = @(Get-ChildItem -LiteralPath $ProfileRoot -File -Force | Where-Object { $_.Name -cmatch '^result-\d+\.json$' })
        if ($results.Count -eq 0) { Write-Output 'The private profile has no result-*.json: the app ended before writing one.'; return }
        $null = [IO.Directory]::CreateDirectory($Destination)
        Assert-OrdinaryDirectoryChain $Destination $false
        foreach ($file in $results) {
            try {
                if (($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 -or $file.Length -gt 65536) { throw 'It is not an ordinary bounded file.' }
                $copy = Join-Path $Destination $file.Name
                [IO.File]::Copy($file.FullName, $copy, $false)
                $result = Read-BoundedJson $copy
                Write-Output ('Private result ' + $file.Name + ': testStatus=' + (Get-LoggedField $result 'testStatus') +
                    ' code=' + (Get-LoggedField $result 'code') + ' failedStage=' + (Get-LoggedField $result 'failedStage') +
                    ' exceptionType=' + (Get-LoggedField $result 'exceptionType'))
                Write-Output ($result | ConvertTo-Json -Depth 4 -Compress)
            } catch { Write-Output ('Private result ' + $file.Name + ' could not be copied or read: ' + $_.Exception.Message) }
        }
        Write-Output ('Private results copied to ' + $Destination)
    } catch { Write-Output ('Private results could not be collected: ' + $_.Exception.Message) }
}

function Invoke-DumpCommand([string]$FilePath, [string]$Arguments, [string]$WorkingDirectory, [string]$LogPath,
    [hashtable]$Environment, [int]$Seconds) {
    $stdout = $LogPath + '.stdout.txt'
    $stderr = $LogPath + '.stderr.txt'
    $command = Start-Process -FilePath $FilePath -ArgumentList $Arguments -WorkingDirectory $WorkingDirectory -WindowStyle Hidden `
        -Environment $Environment -RedirectStandardOutput $stdout -RedirectStandardError $stderr -PassThru
    try {
        $null = $command.Handle
        if (!$command.WaitForExit($Seconds * 1000)) {
            $command.Refresh()
            if (!$command.HasExited) { $command.Kill($true) }
            throw "The diagnostic command exceeded $Seconds seconds."
        }
        if ($command.ExitCode -ne 0) { throw "The diagnostic command exited with code $($command.ExitCode)." }
    } finally {
        $command.Dispose()
        Get-Content -LiteralPath $stdout, $stderr | Write-Host
    }
}

function Save-DesktopTimeoutDump([string]$Exe, [int]$OwnedPid, [string]$Name, [string]$RunRoot, [hashtable]$Environment) {
    $stagingPath = $null
    $phase = 'locate published createdump'
    try {
        $publishRoot = [IO.Path]::GetDirectoryName($Exe)
        if (!(Test-Path -LiteralPath (Join-Path $publishRoot 'createdump.exe') -PathType Leaf)) {
            throw 'createdump.exe is missing from the self-contained publish.'
        }
        Write-Host ("Collecting timeout diagnostics for desktop PID {0}." -f $OwnedPid)
        $phase = 'install dotnet-dump'
        $toolRoot = Join-Path $RunRoot ($Name + '-dump-tool')
        $installArgs = 'tool install dotnet-dump --version 10.0.750501 --tool-path "{0}" --source https://api.nuget.org/v3/index.json --allow-roll-forward' -f $toolRoot
        Invoke-DumpCommand $Dotnet $installArgs $publishRoot (Join-Path $RunRoot ($Name + '-dump-install')) $Environment 30

        # Windows createdump can only dump its parent. Request the published copy through the target CLR.
        $phase = 'collect heap dump'
        $tool = Join-Path $toolRoot 'dotnet-dump.exe'
        $stagingPath = Join-Path ([IO.Path]::GetTempPath()) ('SnuWatcher-runtime-dump-' + [Guid]::NewGuid().ToString('N') + '.dmp')
        $collectArgs = 'collect --process-id {0} --type Heap --output "{1}"' -f $OwnedPid, $stagingPath
        Invoke-DumpCommand $tool $collectArgs $publishRoot (Join-Path $RunRoot ($Name + '-dump-collect')) $Environment 15
        $size = (Get-Item -LiteralPath $stagingPath).Length
        if ($size -eq 0) { throw 'The dump file is empty.' }
        $dumpPath = Join-Path $RunRoot ($Name + '-timeout.dmp')
        Move-Item -LiteralPath $stagingPath -Destination $dumpPath
        Write-Host ("Desktop timeout heap dump: {0} ({1} bytes)" -f $dumpPath, $size)

        $phase = 'print managed stacks'
        $analyzeArgs = 'analyze "{0}" -c "setsymbolserver -disable" -c "setclrpath ." -c "clrstack -all" -c "exit"' -f $dumpPath
        Invoke-DumpCommand $tool $analyzeArgs $publishRoot (Join-Path $RunRoot ($Name + '-dump-stacks')) $Environment 15
    } catch {
        Write-Host ("Desktop timeout dump could not {0}: {1}" -f $phase, $_.Exception.Message)
    } finally {
        try {
            if ($stagingPath -and (Test-Path -LiteralPath $stagingPath)) { Remove-Item -LiteralPath $stagingPath -Force }
        } catch { Write-Host ('Desktop timeout dump staging file could not be removed: ' + $_.Exception.Message) }
    }
}

function Invoke-OwnedDesktop([string]$Exe, [string]$Argument, [string]$Name, [string]$RunRoot) {
    $stdout = Join-Path $RunRoot ($Name + '.stdout.txt')
    $stderr = Join-Path $RunRoot ($Name + '.stderr.json')
    $environment = @{}
    foreach ($nameToRemove in (Get-ChildItem Env: | Where-Object Name -Match 'TOKEN|SECRET|PASSWORD|CREDENTIAL|^ACTIONS_' | Sort-Object Name)) {
        $environment[$nameToRemove.Name] = $null
    }
    if ($environment.Count) { Write-Host ('Desktop environment variables removed: ' + (($environment.Keys | Sort-Object) -join ', ')) }
    $started = [DateTimeOffset]::UtcNow
    $process = Start-Process -FilePath $Exe -ArgumentList $Argument -WorkingDirectory ([IO.Path]::GetDirectoryName($Exe)) -WindowStyle Hidden `
        -Environment $environment -RedirectStandardOutput $stdout -RedirectStandardError $stderr -PassThru
    try {
        # Keep the original process handle alive for process identity and redirected exit-code evidence.
        $ownedHandle = $process.Handle
        if ($null -eq $ownedHandle -or $ownedHandle -eq [IntPtr]::Zero) { throw 'The owned desktop process handle is unavailable.' }
        $ownedPid = $process.Id
        $timedOut = !$process.WaitForExit(45000)
        if ($timedOut) {
            $process.Refresh()
            if (!$process.HasExited) {
                $actualExe = [IO.Path]::GetFullPath($process.MainModule.FileName)
                if (![string]::Equals($actualExe, $Exe, [StringComparison]::OrdinalIgnoreCase)) { throw 'Refusing to terminate an unverified desktop process.' }
                Save-DesktopTimeoutDump $Exe $ownedPid $Name $RunRoot $environment
                $process.Refresh()
                if (!$process.HasExited) { $process.Kill() }
                if (!$process.WaitForExit(5000)) { throw 'The owned desktop process did not stop after its deadline.' }
            }
        }
        $process.WaitForExit()
        $exitCode = $process.ExitCode
        if ($null -eq $exitCode) { throw 'The owned desktop process exit code is unavailable.' }
        $evidence = [PSCustomObject]@{ processId = $ownedPid; exitCode = $exitCode; executablePath = $Exe;
            handleObtained = $true; timedOut = $timedOut; startedAtUtc = $started.ToString('O'); exitedAtUtc = [DateTimeOffset]::UtcNow.ToString('O') }
        [IO.File]::WriteAllText((Join-Path $RunRoot ($Name + '-process.json')), ($evidence | ConvertTo-Json -Compress), [Text.UTF8Encoding]::new($false))
        if ($timedOut) { throw 'Private desktop validation exceeded 45 seconds; its artifacts and profile are preserved.' }
        return [PSCustomObject]@{ ProcessId = $ownedPid; ExitCode = $exitCode; Stdout = $stdout; Stderr = $stderr }
    } finally { $process.Dispose() }
}

if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT -or [IntPtr]::Size -ne 8) { throw 'Run this smoke test from 64-bit PowerShell on Windows.' }
$repoRoot = [IO.Path]::GetFullPath((Split-Path (Split-Path $PSScriptRoot -Parent) -Parent))
$runId = [Guid]::NewGuid().ToString('N')
$artifactParent = [IO.Path]::GetFullPath((Join-Path $repoRoot 'artifacts/DesktopRuntime'))
$runRoot = [IO.Path]::GetFullPath((Join-Path $artifactParent $runId))
$publishRoot = Join-Path $runRoot 'publish'
$validationParent = [IO.Path]::GetFullPath((Join-Path ([IO.Path]::GetTempPath()) 'SnuWatcher-runtime-validation'))
$profileRoot = [IO.Path]::GetFullPath((Join-Path $validationParent $runId))
if (![string]::Equals([IO.Path]::GetDirectoryName($runRoot), $artifactParent, [StringComparison]::OrdinalIgnoreCase) -or
    ![string]::Equals([IO.Path]::GetDirectoryName($profileRoot), $validationParent, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Refusing a runtime validation directory outside its fixed parent.'
}
Assert-OrdinaryDirectoryChain $runRoot $true
Assert-OrdinaryDirectoryChain $profileRoot $true
if ([IO.Directory]::Exists($runRoot) -or [IO.File]::Exists($runRoot) -or [IO.Directory]::Exists($profileRoot) -or [IO.File]::Exists($profileRoot)) {
    throw 'A fresh artifact and private validation run are required; existing files are never overlaid.'
}
$null = [IO.Directory]::CreateDirectory($publishRoot)
Assert-OrdinaryDirectoryChain $runRoot $false
Write-Output ('Desktop runtime artifacts: ' + $runRoot)
Write-Output ('Private validation profile: ' + $profileRoot)

Push-Location $repoRoot
try {
    $expectedSdk = (Get-Content -LiteralPath 'global.json' -Raw | ConvertFrom-Json).sdk.version
    $actualSdk = (& $Dotnet --version | Out-String).Trim()
    if ($LASTEXITCODE -ne 0 -or $actualSdk -cne $expectedSdk) { throw 'Use the SDK pinned by global.json.' }
    & $Dotnet publish 'src/SnuWatcher.Desktop/SnuWatcher.Desktop.csproj' --configuration Release --runtime win-x64 --self-contained true `
        --output $publishRoot --property:RestoreLockedMode=true -m:1 -nr:false
    if ($LASTEXITCODE -ne 0) { throw 'Desktop runtime publish failed; inspect its preserved artifacts.' }
} finally { Pop-Location }
$exe = [IO.Path]::GetFullPath((Join-Path $publishRoot 'SnuWatcher.Desktop.exe'))
if (!(Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'The actual published desktop executable is missing.' }
if (!(Test-Path -LiteralPath (Join-Path $publishRoot 'SnuWatcher.Desktop.runtimeconfig.json') -PathType Leaf) -or
    !(Test-Path -LiteralPath (Join-Path $publishRoot 'coreclr.dll') -PathType Leaf)) { throw 'The published desktop runtime is not self contained.' }

if ([IO.Directory]::Exists($profileRoot) -or [IO.File]::Exists($profileRoot)) { throw 'The private run appeared during publish; refusing to overlay it.' }
$null = [IO.Directory]::CreateDirectory($profileRoot)
Assert-OrdinaryDirectoryChain $profileRoot $false
$markerPath = Join-Path $profileRoot 'runtime-validation.json'
$markerText = '{"format":"snu-runtime-validation-v1","runId":"' + $runId + '"}'
$markerBytes = [Text.UTF8Encoding]::new($false).GetBytes($markerText)
$marker = [IO.File]::Open($markerPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
try { $marker.Write($markerBytes, 0, $markerBytes.Length); $marker.Flush() } finally { $marker.Dispose() }

try {
    $valid = Invoke-OwnedDesktop $exe ('--monitor-validation=' + $runId) 'valid' $runRoot
    if ($valid.ExitCode -ne 0) { throw ('The private desktop runtime exited unsuccessfully; inspect ' + $valid.Stderr) }
    if ([IO.File]::ReadAllText($valid.Stdout).Trim().Length -ne 0 -or [IO.File]::ReadAllText($valid.Stderr).Trim().Length -ne 0) {
        throw 'Successful private runtime validation must keep stdout and stderr empty.'
    }
    Assert-OrdinaryDirectoryChain $profileRoot $false
    $markerInfo = Get-Item -LiteralPath $markerPath -Force
    if ($markerInfo.PSIsContainer -or ($markerInfo.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 -or $markerInfo.Length -ne $markerBytes.Length) {
        throw 'The private validation marker is no longer an ordinary bounded file.'
    }
    if ([IO.File]::ReadAllText($markerPath, [Text.UTF8Encoding]::new($false, $true)) -cne $markerText) { throw 'The private validation marker changed.' }
    $resultPath = Join-Path $profileRoot ('result-' + $valid.ProcessId + '.json')
    $result = Read-BoundedJson $resultPath
    Assert-PassedResult $result $runId
    $database = Get-Item -LiteralPath (Join-Path $profileRoot 'watches.sqlite3') -Force
    if ($database.PSIsContainer -or ($database.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 -or $database.Length -lt 16) {
        throw 'The private runtime did not preserve an ordinary database file.'
    }
} catch {
    Save-PrivateResultEvidence $profileRoot $runRoot
    throw
}
[IO.File]::WriteAllText((Join-Path $runRoot 'result.json'), ($result | ConvertTo-Json -Depth 8 -Compress), [Text.UTF8Encoding]::new($false))

# A malformed validation prefix must exit through its private rejection path, before native/M2 setup.
$invalid = Invoke-OwnedDesktop $exe '--monitor-validation-wrong' 'invalid' $runRoot
if ($invalid.ExitCode -ne 2 -or [IO.File]::ReadAllText($invalid.Stdout).Trim().Length -ne 0) { throw 'Malformed validation input did not exit privately with code 2.' }
$rejection = Read-BoundedJson $invalid.Stderr
Assert-IntegerField $rejection 'schemaVersion' 1
Assert-IntegerField $rejection 'httpRequests' 0
Assert-IntegerField $rejection 'nativeNotificationCalls' 0
if ((Get-RequiredField $rejection 'codePath') -cne 'monitor-validation' -or
    (Get-RequiredField $rejection 'testStatus') -cne 'REJECTED' -or
    (Get-RequiredField $rejection 'code') -cne 'invalid_validation_argument') { throw 'Malformed validation input fell outside its private rejection path.' }
if (Test-Path -LiteralPath (Join-Path $profileRoot ('result-' + $invalid.ProcessId + '.json'))) { throw 'An invalid validation prefix wrote to the marked profile.' }

# An in-app failure must explain itself from the uploaded evidence alone. A database file that is not SQLite fails the
# first stage: the app must exit 2 privately, and its copied FAILED result must name that stage and the exception type.
$failureRunId = [Guid]::NewGuid().ToString('N')
$failureProfileRoot = [IO.Path]::GetFullPath((Join-Path $validationParent $failureRunId))
if (![string]::Equals([IO.Path]::GetDirectoryName($failureProfileRoot), $validationParent, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Refusing a runtime validation directory outside its fixed parent.'
}
Assert-OrdinaryDirectoryChain $failureProfileRoot $true
if ([IO.Directory]::Exists($failureProfileRoot) -or [IO.File]::Exists($failureProfileRoot)) { throw 'A fresh private failure run is required; existing files are never overlaid.' }
$null = [IO.Directory]::CreateDirectory($failureProfileRoot)
Assert-OrdinaryDirectoryChain $failureProfileRoot $false
Write-Output ('Private failure profile: ' + $failureProfileRoot)
[IO.File]::WriteAllText((Join-Path $failureProfileRoot 'runtime-validation.json'),
    ('{"format":"snu-runtime-validation-v1","runId":"' + $failureRunId + '"}'), [Text.UTF8Encoding]::new($false))
[IO.File]::WriteAllText((Join-Path $failureProfileRoot 'watches.sqlite3'), ('This file is not a SQLite database. ' * 32), [Text.UTF8Encoding]::new($false))
$failure = Invoke-OwnedDesktop $exe ('--monitor-validation=' + $failureRunId) 'failure' $runRoot
if ($failure.ExitCode -ne 2 -or [IO.File]::ReadAllText($failure.Stdout).Trim().Length -ne 0 -or [IO.File]::ReadAllText($failure.Stderr).Trim().Length -ne 0) {
    throw 'A failing private validation did not exit 2 with its result kept in the profile.'
}
$failureEvidence = Join-Path $runRoot 'forced-failure'
$failureLog = @(Save-PrivateResultEvidence $failureProfileRoot $failureEvidence)
$failureLog
$failureResultPath = Join-Path $failureEvidence ('result-' + $failure.ProcessId + '.json')
if (!(Test-Path -LiteralPath $failureResultPath -PathType Leaf) -or @(Get-ChildItem -LiteralPath $failureEvidence -Force).Count -ne 1) {
    throw 'The failed run''s private result was not copied into the artifacts.'
}
Assert-FailedResult (Read-BoundedJson $failureResultPath) $failureRunId 'openHost' @()
$loggedStage = 'Private result result-' + $failure.ProcessId + '.json: testStatus=FAILED code=desktop_runtime_validation_failed failedStage=openHost exceptionType=*'
if (@($failureLog | Where-Object { $_ -clike $loggedStage }).Count -ne 1) { throw 'The failed run''s code and stage were not logged.' }
Write-Output 'A forced in-app failure left a FAILED result naming its stage and exception type, and it was copied into the artifacts.'
$result | ConvertTo-Json -Depth 8 -Compress
Write-Output 'Published desktop private-runtime validation passed with simulated notification acceptance. No live HTTP or OS notification was used.'
