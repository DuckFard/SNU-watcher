[CmdletBinding()]
param([ValidateSet('Run', 'Listen', 'Test', 'Elevated', 'Stop')] [string] $Phase = 'Run', [string] $ExpectedSid)

if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted') {
    throw 'This test installs SNU Watcher and uses its normal profile. Run only on a GitHub-hosted Actions runner.'
}
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Set-StrictMode -Version Latest

$repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$work = Join-Path $repo 'artifacts/upgrade-from-1-0-0'
$evidence = Join-Path $work 'evidence'
$listenerLog = Join-Path $evidence 'listener.log'
$pidFile = Join-Path $work 'listener-pid'
$ready = Join-Path $work 'listener-ready'
$stop = Join-Path $work 'listener-stop'
$stopped = Join-Path $work 'listener-stopped'
$snuHost = 'sugang.snu.ac.kr'
$loopback = [Net.IPAddress]::Parse('127.65.43.21')
$releaseCommit = '5f19e9b62b0847bc23cb568b489fd4c9263573ef'

function Wait-ForMarker($marker, $process) {
    $deadline = [Diagnostics.Stopwatch]::StartNew()
    while (!(Test-Path -LiteralPath $marker)) {
        if ($process.HasExited -or $deadline.Elapsed.TotalSeconds -ge 20) {
            throw "The SNU listener did not reach $marker. See listener logs."
        }
        Start-Sleep -Milliseconds 100
    }
}

function Assert-SnuBlocked {
    if (!(Test-Path -LiteralPath $ready) -or (Test-Path -LiteralPath $stopped)) { throw 'SNU listeners are unavailable.' }
    $process = Get-Process -Id ([int](Get-Content -LiteralPath $pidFile))
    $process.Dispose()
    $addresses = @([Net.Dns]::GetHostAddresses($snuHost))
    if ($addresses.Count -ne 1 -or !$addresses[0].Equals($loopback)) { throw 'SNU did not resolve exclusively to the test loopback address.' }
    if (Select-String -LiteralPath $listenerLog -Pattern '^Connection ') { throw 'An unexpected connection to SNU reached the loopback listener.' }
}

function Invoke-StandardUserTest {
    Assert-SnuBlocked
    $name = 'SnuUpgrade-' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
    $random = [Security.Cryptography.RandomNumberGenerator]::GetBytes(32)
    $password = ConvertTo-SecureString ('aA1!' + [Convert]::ToBase64String($random)) -AsPlainText -Force
    [Array]::Clear($random)
    $account = $null
    $process = $null
    $originalAcl = Get-Acl -LiteralPath $repo
    try {
        $account = New-LocalUser -Name $name -Password $password
        if ($account.SID -notin (Get-LocalGroupMember -SID 'S-1-5-32-545').SID) {
            Add-LocalGroupMember -SID 'S-1-5-32-545' -Member $account
        }
        $acl = Get-Acl -LiteralPath $repo
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($account.SID, 'Modify',
            'ContainerInherit, ObjectInherit', 'None', 'Allow'))
        Set-Acl -LiteralPath $repo -AclObject $acl

        $config = ConvertTo-Json -Compress -InputObject @{
            script = $PSCommandPath
            repo = $repo.Replace('\', '/')
            sid = $account.SID.Value
            sdk = $env:DOTNET_ROOT
            gitDirectory = Split-Path -Parent (Get-Command git.exe).Source
            githubActions = $env:GITHUB_ACTIONS
            runnerEnvironment = $env:RUNNER_ENVIRONMENT
        }
        $child = {
            param($config)
            $ErrorActionPreference = 'Stop'
            $env:GITHUB_ACTIONS = $config.githubActions
            $env:RUNNER_ENVIRONMENT = $config.runnerEnvironment
            $env:DOTNET_ROOT = $config.sdk
            $env:PATH = "$($config.sdk);$($config.gitDirectory);$env:PATH"
            $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
            $env:DOTNET_NOLOGO = '1'
            # Only this checkout belongs to a different user on the disposable runner.
            $env:GIT_CONFIG_COUNT = '1'
            $env:GIT_CONFIG_KEY_0 = 'safe.directory'
            $env:GIT_CONFIG_VALUE_0 = $config.repo
            & $config.script -Phase Test -ExpectedSid $config.sid
        }
        # CreateProcessWithLogonW limits the command line to 1,024 characters. The bootstrap carries only paths and the expected SID.
        $bootstrap = Join-Path $work 'standard-user.ps1'
        Set-Content -LiteralPath $bootstrap -Value "& { $child } ('$($config.Replace("'", "''"))' | ConvertFrom-Json)"
        $start = [Diagnostics.ProcessStartInfo]::new((Join-Path $PSHOME 'pwsh.exe'), "-NoProfile -NonInteractive -WindowStyle Hidden -OutputFormat Text -File `"$bootstrap`"")
        $start.Domain = $env:COMPUTERNAME
        $start.UserName = $name
        $start.Password = $password
        $start.LoadUserProfile = $true
        $start.UseShellExecute = $false
        $start.WorkingDirectory = $repo
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        $process = [Diagnostics.Process]::Start($start)
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(720000)) { throw 'The standard-user upgrade test exceeded twelve minutes.' }
        Write-Output ($stdout.GetAwaiter().GetResult())
        Write-Host ($stderr.GetAwaiter().GetResult())
        if ($process.ExitCode -ne 0) { throw "The standard-user upgrade test exited with code $($process.ExitCode)." }
        Assert-SnuBlocked
    } finally {
        if ($process) {
            if (!$process.HasExited) {
                $process.Kill($true)
                $null = $process.WaitForExit(5000)
            }
            $process.Dispose()
        }
        try { Set-Acl -LiteralPath $repo -AclObject $originalAcl }
        finally {
            try { if ($account) { Remove-LocalUser -SID $account.SID } }
            finally { $password.Dispose() }
        }
    }
}

if ($Phase -eq 'Listen') {
    $hosts = Join-Path $env:SystemRoot 'System32/drivers/etc/hosts'
    $original = [IO.File]::ReadAllBytes($hosts)
    $listeners = @()
    $restoreIis = $false
    try {
        [IO.File]::AppendAllText($hosts, "`r`n$loopback $snuHost`r`n", [Text.Encoding]::ASCII)
        Clear-DnsClientCache
        # The hosted Windows image's default IIS site binds port 80 on every address.
        $iis = Get-Service -Name W3SVC -ErrorAction SilentlyContinue
        if ($iis -and $iis.Status -eq 'Running') {
            Stop-Service -Name W3SVC
            $restoreIis = $true
            Write-Output 'Stopped the runner IIS web service to free TCP port 80.'
        }
        foreach ($port in 80, 443) {
            $listener = [Net.Sockets.TcpListener]::new($loopback, $port)
            $listeners += $listener
            $listener.Server.ExclusiveAddressUse = $true
            $listener.Start()
            Write-Output "Listening on ${loopback}:$port"
        }
        $null = New-Item -ItemType File -Path $ready
        $deadline = [Diagnostics.Stopwatch]::StartNew()
        do {
            foreach ($listener in $listeners) {
                while ($listener.Pending()) {
                    $client = $listener.AcceptTcpClient()
                    try { Write-Output "Connection $($client.Client.RemoteEndPoint) to $($listener.LocalEndpoint)" }
                    finally { $client.Dispose() }
                }
            }
            if (Test-Path -LiteralPath $stop) { break }
            if ($deadline.Elapsed.TotalMinutes -ge 15) { throw 'The SNU listener reached its deadline.' }
            Start-Sleep -Milliseconds 50
        } while ($true)
    } finally {
        foreach ($listener in $listeners) { $listener.Stop() }
        [IO.File]::WriteAllBytes($hosts, $original)
        Clear-DnsClientCache
        if ($restoreIis) {
            Start-Service -Name W3SVC
            Write-Output 'Restored the runner IIS web service.'
        }
        Write-Output 'Stopped listeners and restored hosts.'
        $null = New-Item -ItemType File -Path $stopped
    }
    return
}

if ($Phase -eq 'Run') {
    if (Test-Path -LiteralPath $work) { throw 'The upgrade job requires a fresh working directory.' }
    $null = New-Item -ItemType Directory -Path $evidence
    $process = Start-Process -FilePath (Join-Path $PSHOME 'pwsh.exe') -ArgumentList "-NoProfile -File `"$PSCommandPath`" -Phase Listen" `
        -RedirectStandardOutput $listenerLog -RedirectStandardError (Join-Path $evidence 'listener-error.log') -WindowStyle Hidden -PassThru
    try {
        Set-Content -LiteralPath $pidFile -Value $process.Id
        Wait-ForMarker $ready $process
        Assert-SnuBlocked
        # Use the same installer bundled in the pinned setup-dotnet action. The listener must start before SDK setup
        # and stay in this workflow step, since background processes do not survive the runner's step boundary.
        git fetch --depth=1 --no-tags origin refs/tags/v1.0.0
        if ((git rev-parse 'FETCH_HEAD^{commit}') -cne $releaseCommit) { throw 'The v1.0.0 tag no longer identifies the expected source.' }
        $seedSdk = (git show "${releaseCommit}:global.json" | Out-String | ConvertFrom-Json).sdk.version
        $sdk = (Get-Content -LiteralPath (Join-Path $repo 'global.json') -Raw | ConvertFrom-Json).sdk.version
        $sdkInstaller = Join-Path $work 'install-dotnet.ps1'
        Invoke-WebRequest -Uri 'https://raw.githubusercontent.com/actions/setup-dotnet/a98b56852c35b8e3190ac28c8c2271da59106c68/externals/install-dotnet.ps1' -OutFile $sdkInstaller
        $env:DOTNET_ROOT = Join-Path $work 'dotnet'
        foreach ($version in @($seedSdk, $sdk) | Select-Object -Unique) {
            & (Join-Path $PSHOME 'pwsh.exe') -NoProfile -NonInteractive -ExecutionPolicy Unrestricted -File $sdkInstaller `
                -Version $version -InstallDir $env:DOTNET_ROOT -NoPath
        }
        $env:PATH = "$env:DOTNET_ROOT;$env:PATH"
        if ((dotnet --version) -cne $sdk) { throw 'The upgrade test requires the SDK pinned in global.json.' }
        Invoke-StandardUserTest
        & $PSCommandPath -Phase Elevated
    } finally {
        $process.Dispose()
        & $PSCommandPath -Phase Stop
    }
    return
}

if ($Phase -eq 'Stop') {
    if (!(Test-Path -LiteralPath $pidFile)) { throw 'The SNU listener process never started.' }
    $process = Get-Process -Id ([int](Get-Content -LiteralPath $pidFile)) -ErrorAction SilentlyContinue
    $null = New-Item -ItemType File -Path $stop
    if ($process) {
        try {
            Wait-ForMarker $stopped $process
            if (!$process.WaitForExit(5000)) { throw 'The SNU listener process did not exit.' }
        } finally { $process.Dispose() }
    }
    if (!(Test-Path -LiteralPath $stopped)) { throw 'The SNU listener did not restore hosts.' }
    Get-Content -LiteralPath $listenerLog
    if (Select-String -LiteralPath $listenerLog -Pattern '^Connection ') { throw 'An unexpected connection to SNU reached the loopback listener.' }
    if ((Get-Item -LiteralPath (Join-Path $evidence 'listener-error.log')).Length) { throw 'The SNU listener wrote an error.' }
    return
}

Assert-SnuBlocked
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$isAdministrator = [Security.Principal.WindowsPrincipal]::new($identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
$localAppData = [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
if ($Phase -eq 'Elevated') {
    if (!$isAdministrator -or $localAppData -ne $env:LOCALAPPDATA) {
        throw 'The elevated uninstall test requires the runner administrator token and profile.'
    }
    Write-Output "Elevated case token proof: WindowsPrincipal.IsInRole(Administrator) = $isAdministrator."
} elseif (!$ExpectedSid -or $identity.User.Value -ne $ExpectedSid -or $isAdministrator -or $localAppData -ne $env:LOCALAPPDATA) {
    throw "Expected the standard test user's loaded profile. WindowsPrincipal.IsInRole(Administrator) = $isAdministrator."
} else {
    Write-Output "Standard-user profile verified. WindowsPrincipal.IsInRole(Administrator) = $isAdministrator."
}
$appId = 'DuckFard.SnuWatcher'
$installerAppId = '{9F9D8A03-BEA5-4CC9-AB54-33AB43B8E9C4}'
$uninstallId = "${installerAppId}_is1"
$installDir = Join-Path $env:LOCALAPPDATA 'Programs\DuckFard\SNU Watcher'
$exe = Join-Path $installDir 'SnuWatcher.Desktop.exe'
$appDll = Join-Path $installDir 'SnuWatcher.Desktop.dll'
$startupCommand = "`"$exe`" --background"
$profileDir = Join-Path $env:LOCALAPPDATA 'DuckFard/SnuWatcher'
$vendorKey = 'HKCU:\Software\DuckFard'
$settingsKey = Join-Path $vendorKey 'SnuWatcher'
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$approvalKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run'
$manifest = Join-Path $evidence 'seed-manifest.json'

function Get-UninstallEntries {
    foreach ($root in 'HKCU:\Software', 'HKLM:\Software', 'HKLM:\Software\WOW6432Node') {
        $path = Join-Path $root 'Microsoft\Windows\CurrentVersion\Uninstall'
        if (Test-Path -LiteralPath $path) {
            Get-ChildItem -LiteralPath $path | Where-Object { $_.PSChildName -like "$installerAppId*" }
        }
    }
}

function Invoke-SilentSetup($path, $logName, [switch] $Uninstall) {
    Assert-SnuBlocked
    $admin = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if ($admin) { throw 'Setup must run without administrator privileges.' }
    Write-Output "$logName token proof: WindowsPrincipal.IsInRole(Administrator) = $admin"
    $elapsed = [Diagnostics.Stopwatch]::StartNew()
    $exitCode = Invoke-SilentInstaller $path $logName
    if ($exitCode -ne 0) { throw "$logName exited with code $exitCode." }
    # Inno's detached cleanup can remove the last uninstaller files after the original process exits.
    while ($Uninstall -and (Test-Path -LiteralPath $installDir) -and @(Get-ChildItem -LiteralPath $installDir -Force -ErrorAction SilentlyContinue).Count) {
        if ($elapsed.Elapsed.TotalSeconds -ge 120) { throw "$logName left the installation folder nonempty after its two-minute deadline." }
        Start-Sleep -Milliseconds 100
    }
    Assert-SnuBlocked
    if (Get-Process -Name 'SnuWatcher.Desktop' -ErrorAction SilentlyContinue) { throw 'SNU Watcher unexpectedly remained running.' }
}

function Invoke-SilentInstaller($path, $logName) {
    $log = Join-Path $evidence $logName
    $elapsed = [Diagnostics.Stopwatch]::StartNew()
    $process = Start-Process -FilePath $path -ArgumentList "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG=`"$log`"" `
        -WindowStyle Hidden -PassThru
    try {
        $null = $process.Handle
        $remaining = [Math]::Max(0, 120000 - $elapsed.ElapsedMilliseconds)
        if (!$process.WaitForExit([int]$remaining)) {
            $process.Kill($true)
            $null = $process.WaitForExit(5000)
            throw "$logName exceeded its two-minute deadline."
        }
        return $process.ExitCode
    } finally { $process.Dispose() }
}

function Assert-Installed($version) {
    if (!(Test-Path -LiteralPath $exe -PathType Leaf)) { throw "The installed executable is missing at $exe." }
    $entries = @(Get-UninstallEntries)
    if ($entries.Count -ne 1 -or $entries[0].Name -ne "HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Uninstall\$uninstallId") {
        throw 'Expected a single per-user uninstall entry for the stable AppId.'
    }
    $entry = $entries[0]
    if ($entry.GetValue('DisplayVersion') -cne $version -or $entry.GetValue('InstallLocation').TrimEnd('\') -ne $installDir) {
        throw "Unexpected installed version or location. Expected $version in $installDir."
    }
    $group = Join-Path ([Environment]::GetFolderPath('Programs')) 'SNU Watcher'
    $shortcut = Join-Path $group 'SNU Watcher.lnk'
    if (!(Test-Path -LiteralPath $shortcut -PathType Leaf)) { throw 'The per-user Start menu shortcut is missing.' }
    $shell = New-Object -ComObject Shell.Application
    $item = $shell.NameSpace($group).ParseName('SNU Watcher.lnk')
    $launcher = (New-Object -ComObject WScript.Shell).CreateShortcut($shortcut)
    if ($item.ExtendedProperty('System.AppUserModel.ID') -cne $appId -or $launcher.TargetPath -ne $exe) {
        throw 'The Start menu shortcut has an unexpected AppUserModelID or target.'
    }
    return $entry
}

function Get-UninstallerPath($entry) {
    $uninstallCommand = $entry.GetValue('UninstallString')
    if ($uninstallCommand -notmatch '^"(?<exe>[^"\r\n]+)"$') { throw 'Unexpected uninstall command.' }
    $uninstaller = $Matches.exe
    if ((Split-Path -Parent $uninstaller) -ne $installDir -or (Split-Path -Leaf $uninstaller) -notmatch '^unins\d{3}\.exe$') {
        throw 'The uninstall entry does not point to an Inno uninstaller in the installation folder.'
    }
    return $uninstaller
}

if ($Phase -eq 'Elevated') {
    if ((Test-Path -LiteralPath $installDir) -or @(Get-UninstallEntries).Count -ne 0) {
        throw 'Expected a clean runner administrator account.'
    }
    $buildRoot = Get-Content -LiteralPath (Join-Path $work 'candidate-build-root')
    $build = Get-Content -LiteralPath (Join-Path $buildRoot 'build-manifest.json') -Raw | ConvertFrom-Json
    Write-Output 'Silently installing the candidate per-user for the runner administrator.'
    $exitCode = Invoke-SilentInstaller (Join-Path $buildRoot "installer/$($build.installer.name)") 'install-elevated.log'
    if ($exitCode -ne 0) { throw "Elevated installation exited with code $exitCode." }
    $entry = Assert-Installed $build.version
    $uninstaller = Get-UninstallerPath $entry
    $beforeUninstall = @(Get-ChildItem -LiteralPath $installDir -Recurse -Force | Sort-Object FullName | Select-Object -ExpandProperty FullName)

    Assert-SnuBlocked
    $logName = 'uninstall-elevated.log'
    Write-Output 'Checking that elevated silent uninstall aborts when notification cleanup fails.'
    $exitCode = Invoke-SilentInstaller $uninstaller $logName
    if ($exitCode -eq 0) { throw 'Elevated uninstall reported success despite failed notification cleanup.' }
    if (!(Select-String -LiteralPath (Join-Path $evidence $logName) -SimpleMatch 'SNU Watcher could not stop or remove its notification registration.')) {
        throw 'Elevated uninstall did not log the cleanup failure.'
    }
    if ((Get-UninstallerPath (Assert-Installed $build.version)) -ne $uninstaller) {
        throw 'Elevated uninstall changed the registered uninstaller.'
    }
    $afterUninstall = @(Get-ChildItem -LiteralPath $installDir -Recurse -Force | Sort-Object FullName | Select-Object -ExpandProperty FullName)
    if (Compare-Object -ReferenceObject $beforeUninstall -DifferenceObject $afterUninstall -CaseSensitive) {
        throw 'Elevated uninstall changed the installation folder contents.'
    }
    Assert-SnuBlocked
    Write-Output "Elevated silent uninstall exited with code $exitCode before the two-minute deadline, logged the cleanup failure and kept the installation and uninstall entry."
    return
}

function Save-ProfileHashes($name) {
    if (!(Test-Path -LiteralPath (Join-Path $profileDir 'watches.sqlite3') -PathType Leaf)) { throw 'The seeded database is missing.' }
    $hashes = @(Get-ChildItem -LiteralPath $profileDir -Recurse -File -Force | Sort-Object FullName | ForEach-Object {
        [ordered]@{ path = [IO.Path]::GetRelativePath($profileDir, $_.FullName); sha256 = (Get-FileHash -LiteralPath $_.FullName).Hash }
    })
    $json = ConvertTo-Json -InputObject $hashes
    Set-Content -LiteralPath (Join-Path $evidence "$name.json") -Value $json
    return $json
}

function Copy-UninstallDiagnostics($name) {
    $path = Join-Path $profileDir $name
    if (!(Test-Path -LiteralPath $path)) { return }
    $file = Get-Item -LiteralPath $path -Force
    if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $file.Length -lt 1 -or $file.Length -gt 4096) {
        throw 'Expected a native uninstall diagnostics file no larger than 4 KiB.'
    }
    $copy = Join-Path $evidence $name
    Copy-Item -LiteralPath $path -Destination $copy
    return $copy
}

function Assert-UninstallDiagnostics($path) {
    $report = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json -AsHashtable -DateKind String -Depth 2
    $expected = @{
        stage = 'unregistered'
        status = 'Retained notifications and notification registration removed'
        configuredAppIdentity = $appId
        instanceOwner = $true
        notificationId = $null
        visibleBannerConfirmed = $false
        cleanVmGatePassed = $false
        build = "$($build.version)+$($build.source.revision)"
    }
    $timestamp = [DateTimeOffset]::MinValue
    if ($report -isnot [Collections.IDictionary] -or $report.Count -ne ($expected.Count + 1) -or
        $report['observedAt'] -isnot [string] -or ![DateTimeOffset]::TryParse($report['observedAt'], [ref] $timestamp)) {
        throw 'Unexpected native uninstall diagnostics format.'
    }
    foreach ($key in $expected.Keys) {
        if (!$report.Contains($key) -or ![object]::Equals($report[$key], $expected[$key])) {
            throw "Unexpected native uninstall diagnostics field: $key."
        }
    }
}

function Assert-RegistryFixture {
    if ((Get-ItemPropertyValue -LiteralPath $runKey -Name $appId) -cne $startupCommand -or
        (Get-ItemPropertyValue -LiteralPath $approvalKey -Name $appId)[0] -ne 2 -or
        (Get-ItemPropertyValue -LiteralPath $settingsKey -Name 'CheckForUpdates') -ne 1) {
        throw 'The upgrade did not preserve the startup and update settings to be checked by uninstall.'
    }
}

if ((Test-Path -LiteralPath $installDir) -or (Test-Path -LiteralPath $profileDir) -or
    (Test-Path -LiteralPath $vendorKey) -or @(Get-UninstallEntries).Count -ne 0) { throw 'Expected a clean upgrade runner.' }

Write-Output 'Downloading and checking the pinned v1.0.0 installer.'
$oldName = 'SnuCourseWatcher-1.0.0-windows-x64-Setup.exe'
$oldSetup = Join-Path $work $oldName
Invoke-WebRequest -Uri "https://github.com/DuckFard/SNU-watcher/releases/download/v1.0.0/$oldName" -OutFile $oldSetup
$oldHash = (Get-FileHash -LiteralPath $oldSetup -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -LiteralPath (Join-Path $evidence 'release-installer.sha256') -Value $oldHash
if ($oldHash -cne 'e127cebe3a8d056d15a64acf012594382c62e75412a77cdf268f2b5ce82ccf80') { throw 'The v1.0.0 installer SHA-256 does not match.' }
Write-Output 'Silently installing SNU Watcher 1.0.0.'
Invoke-SilentSetup $oldSetup 'install-1.0.0.log'
$null = Assert-Installed '1.0.0'
$oldAppHash = (Get-FileHash -LiteralPath $appDll).Hash

Write-Output 'Seeding the profile with the v1.0.0 code.'
$tagTree = Join-Path $work 'v1.0.0'
git worktree add --detach $tagTree $releaseCommit
$seedProject = Join-Path $repo 'tests/upgrade/Seed/Seed.csproj'
Push-Location -LiteralPath $tagTree
try {
    Write-Output "Seeder SDK: $(dotnet --version)"
    dotnet restore $seedProject --locked-mode "-p:ReleaseSourceRoot=$tagTree"
    dotnet build $seedProject -c Release --no-restore "-p:ReleaseSourceRoot=$tagTree" -o (Join-Path $work 'seed')
} finally {
    Pop-Location
}
dotnet (Join-Path $work 'seed/Seed.dll') $profileDir $manifest 2>&1 | Tee-Object -FilePath (Join-Path $evidence 'seed.log')

Write-Output 'Building and silently installing the candidate over 1.0.0.'
$command = Get-Command ISCC.exe -ErrorAction SilentlyContinue
$compiler = if ($command) { $command.Source } else { Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6/ISCC.exe' }
if (!(Test-Path -LiteralPath $compiler -PathType Leaf)) { throw 'Inno Setup 6 is required.' }
$buildOutput = @(& (Join-Path $repo 'scripts/Build-Native.ps1') -IsccPath $compiler | ForEach-Object { Write-Host $_; $_ })
$roots = @($buildOutput | Where-Object { $_ -is [string] -and $_.StartsWith('Build output root: ') })
if ($roots.Count -ne 1) { throw 'Cannot identify the isolated native build.' }
$buildRoot = $roots[0].Substring('Build output root: '.Length)
$build = Get-Content -LiteralPath (Join-Path $buildRoot 'build-manifest.json') -Raw | ConvertFrom-Json
$expectedExeHash = (Get-FileHash -LiteralPath (Join-Path $buildRoot 'publish/SnuWatcher.Desktop.exe')).Hash
$expectedAppHash = (Get-FileHash -LiteralPath (Join-Path $buildRoot 'publish/SnuWatcher.Desktop.dll')).Hash

$beforeUpgrade = Save-ProfileHashes 'profile-before-upgrade'
foreach ($key in $runKey, $approvalKey, $settingsKey) {
    if (!(Test-Path -LiteralPath $key)) { $null = New-Item -Path $key -Force }
}
$null = New-ItemProperty -LiteralPath $runKey -Name $appId -Value $startupCommand -PropertyType String
$null = New-ItemProperty -LiteralPath $approvalKey -Name $appId -Value ([byte[]]@(2,0,0,0,0,0,0,0,0,0,0,0)) -PropertyType Binary
$null = New-ItemProperty -LiteralPath $settingsKey -Name 'CheckForUpdates' -Value 1 -PropertyType DWord
Invoke-SilentSetup (Join-Path $buildRoot "installer/$($build.installer.name)") 'install-candidate.log'
$entry = Assert-Installed $build.version
$installedExe = Get-Item -LiteralPath $exe
$installedHash = (Get-FileHash -LiteralPath $exe).Hash
if ($installedExe.VersionInfo.FileVersion -cne $build.installerVersion -or $installedHash -cne $expectedExeHash) {
    throw 'The installed executable does not match the candidate file version and SHA-256.'
}
if ($expectedAppHash -ceq $oldAppHash -or (Get-FileHash -LiteralPath $appDll).Hash -cne $expectedAppHash) {
    throw 'The installed desktop assembly was not replaced by the candidate assembly.'
}
Write-Output "Installed candidate $($build.version) with executable version $($installedExe.VersionInfo.FileVersion) and SHA-256 $installedHash."
if ((Save-ProfileHashes 'profile-after-upgrade') -cne $beforeUpgrade) { throw 'The installer changed the seeded profile files.' }
Assert-RegistryFixture

Write-Output 'Checking the old data with the candidate store and running history retention.'
Assert-SnuBlocked
$readProject = Join-Path $repo 'tests/upgrade/Read/Read.csproj'
Write-Output "Reader SDK: $(dotnet --version)"
dotnet restore $readProject --locked-mode
dotnet build $readProject -c Release --no-restore -o (Join-Path $work 'read')
dotnet (Join-Path $work 'read/Read.dll') $profileDir $manifest 2>&1 | Tee-Object -FilePath (Join-Path $evidence 'harness.log')

Write-Output 'Silently uninstalling the candidate and checking that the profile survived.'
$beforeUninstall = Save-ProfileHashes 'profile-before-uninstall'
$uninstaller = Get-UninstallerPath $entry
$diagnosticsName = 'native-diagnostics.json'
try { Invoke-SilentSetup $uninstaller 'uninstall-candidate.log' -Uninstall }
finally { $diagnosticsCopy = Copy-UninstallDiagnostics $diagnosticsName }
$beforeUninstallFiles = @($beforeUninstall | ConvertFrom-Json)
$afterUninstallFiles = @((Save-ProfileHashes 'profile-after-uninstall') | ConvertFrom-Json)
if ($diagnosticsName -cin $beforeUninstallFiles.path -and $diagnosticsName -cnotin $afterUninstallFiles.path) {
    throw 'The uninstaller removed the existing native diagnostic report.'
}
$beforeUninstallData = @($beforeUninstallFiles | Where-Object path -cne $diagnosticsName)
$afterUninstallData = @($afterUninstallFiles | Where-Object path -cne $diagnosticsName)
if ((ConvertTo-Json -InputObject $afterUninstallData) -cne (ConvertTo-Json -InputObject $beforeUninstallData)) {
    throw 'The uninstaller changed the profile files other than its native diagnostic report.'
}
if (!$diagnosticsCopy) { throw 'Uninstall did not report successful notification unregistration.' }
Assert-UninstallDiagnostics $diagnosticsCopy
if (@(Get-UninstallEntries).Count -ne 0 -or (Test-Path -LiteralPath $settingsKey) -or (Test-Path -LiteralPath $vendorKey)) {
    throw 'The uninstaller left an app registry key behind.'
}
foreach ($key in $runKey, $approvalKey) {
    if ((Test-Path -LiteralPath $key) -and $appId -in (Get-Item -LiteralPath $key).GetValueNames()) {
        throw "The uninstaller left the $appId value in $key."
    }
}
if ((Test-Path -LiteralPath $installDir) -and @(Get-ChildItem -LiteralPath $installDir -Force).Count) {
    throw 'The installation folder is not empty after uninstall.'
}
Write-Output 'Silent upgrade, compatibility read and uninstall passed.'
Set-Content -LiteralPath (Join-Path $work 'candidate-build-root') -Value $buildRoot
