function Refuses-LaptopTrialRecovery([scriptblock] $Action, [string] $Code, [string] $Name) {
    $actual = $null
    try { & $Action | Out-Null } catch { $actual = $_.Exception.Message }
    $reported = if ($actual -cmatch '^LaptopTrial\.[A-Za-z0-9]+$') { $actual } else { 'no recognized refusal' }
    Check ($actual -ceq ('LaptopTrial.' + $Code)) ($Name + ' [observed: ' + $reported + ']')
}

function Test-LaptopTrialRecovery($Module, [string] $PackageRoot, [string] $ScratchRoot, $Configuration,
    [Security.Cryptography.X509Certificates.StoreLocation] $TrustStore) {
    # Exercise real NTFS, DPAPI and child processes. Isolate every reservation
    # from the operator's profiles and substitute only the SQL and health probes.
    $previousAppData = $env:LOCALAPPDATA
    $env:LOCALAPPDATA = Join-Path $ScratchRoot 'isolated-appdata'
    $cert = $null
    $unrelated = $null
    $ports = @(
        [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0),
        [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    )
    $store = [Security.Cryptography.X509Certificates.X509Store]::new('Root', $TrustStore)
    try {
        Write-Host ('LAPTOP_RECOVERY_FIXTURES: preparing trust in ' + $TrustStore)
        $store.Open('ReadWrite')
        $cert = New-SelfSignedCertificate -Type SSLServerAuthentication -DnsName 'localhost' -CertStoreLocation 'Cert:\CurrentUser\My'
        $trusted = [Security.Cryptography.X509Certificates.X509Certificate2]::new($cert.RawData)
        try { $store.Add($trusted) } finally { $trusted.Dispose() }
        Write-Host 'LAPTOP_RECOVERY_FIXTURES: trust installed'
        foreach ($port in $ports) { $port.Start() }
        $config = $Configuration | ConvertTo-Json | ConvertFrom-Json
        $config.origin = 'https://localhost:' + ([Net.IPEndPoint] $ports[0].LocalEndpoint).Port
        $fixtureRoot = Join-Path $ScratchRoot 'recovery-fixture'
        New-LaptopTrialPrivateDirectory $fixtureRoot
        $config.certificatePath = Join-Path $fixtureRoot 'fixture.pfx'
        [IO.File]::WriteAllBytes($config.certificatePath, $cert.Export('Pfx', $config.certificatePassword))
        $configPath = Join-Path $fixtureRoot 'config.json'
        [IO.File]::WriteAllText($configPath, ($config | ConvertTo-Json))
        & $Module { param($c, $p) Set-LaptopTrialPrivateAcl $c $false; Set-LaptopTrialPrivateAcl $p $false } $configPath $config.certificatePath
        $childScript = Join-Path $fixtureRoot 'child.ps1'
        [IO.File]::WriteAllText($childScript, 'Start-Sleep -Seconds 120')
        # Give each fixture a distinct image name so unrelated shell processes
        # cannot race this fixture's Win32_Process recovery lookup.
        $exe = Join-Path $fixtureRoot ('trial-child-' + [Guid]::NewGuid().ToString('N') + '.exe')
        Copy-Item -LiteralPath (Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe') -Destination $exe
        $unrelatedInfo = New-LaptopTrialProcessStartInfo $exe @('-NoProfile', '-NonInteractive', '-File', $childScript) $fixtureRoot @{}
        $unrelated = [Diagnostics.Process]::Start($unrelatedInfo)
        [void] $unrelated.Handle
        & $Module {
            param($exe, $childScript)
            $script:fixtureDotNet = $exe
            $script:fixtureChildScript = $childScript
            $script:fixtureDatabase = [pscustomobject]@{ server = 'TEST-INSTANCE'; version = '14.fixture'; edition = 'fixture'; database = 'TEST-DATABASE'; databaseId = '7'; created = '2026-11-30T01:00:00'; deploymentEpoch = [Guid]::NewGuid().ToString('D') }
            $script:fixtureOriginalWrite = (Get-Command Write-LaptopTrialProtectedJson).ScriptBlock
            $script:fixtureOriginalStart = (Get-Command Start-LaptopTrialProcess).ScriptBlock
            $script:fixtureOriginalInfo = (Get-Command New-LaptopTrialProcessStartInfo).ScriptBlock
            $script:fixtureOriginalCleanup = (Get-Command Stop-LaptopTrialCreatedProcess).ScriptBlock
            $script:fixtureOriginalObservation = (Get-Command Get-LaptopTrialObservedProcess).ScriptBlock
            $script:fixtureOriginalPublish = (Get-Command Publish-LaptopTrialInitialState).ScriptBlock
            $script:fixtureOriginalPreparationPublish = (Get-Command Publish-LaptopTrialPreparation).ScriptBlock
            $script:fixtureStageLock = $null
            $script:fixtureLaunches = [Collections.Generic.List[object]]::new()
            $script:fixtureFault = ''
            $script:fixtureUnavailable = $false
            $script:fixtureRefuseCleanup = $false
            $script:fixtureAdmitting = $false
            $script:fixtureRejectedChildren = [Collections.Generic.List[Diagnostics.Process]]::new()
            function script:Get-LaptopTrialDatabaseIdentity($Configuration) {
                if ($script:fixtureUnavailable) { Refuse-LaptopTrial 'DatabaseNotPrepared' }
                return ($script:fixtureDatabase | ConvertTo-Json | ConvertFrom-Json)
            }
            function script:Get-LaptopTrialDotNet($Configuration) { return $script:fixtureDotNet }
            function script:Assert-LaptopTrialHealth($State) { }
            function script:New-LaptopTrialProcessStartInfo($Executable, $Arguments, $WorkingDirectory, $Settings) {
                return (& $script:fixtureOriginalInfo $script:fixtureDotNet @('-NoProfile', '-NonInteractive', '-File', $script:fixtureChildScript) $WorkingDirectory $Settings)
            }
            function script:Start-LaptopTrialProcess($Info, [string] $PackageHash, [string] $LogPrefix, [switch] $KeepHandle) {
                $parameters = @{ Info = $Info; PackageHash = $PackageHash; LogPrefix = $LogPrefix }
                if ($KeepHandle) { $parameters.KeepHandle = $true }
                $script:fixtureAdmitting = $true
                try { $launch = & $script:fixtureOriginalStart @parameters }
                finally { $script:fixtureAdmitting = $false }
                $identity = if ($KeepHandle) { $launch.identity } else { $launch }
                $child = [Diagnostics.Process]::GetProcessById([int] $identity.pid)
                [void] $child.Handle
                $script:fixtureLaunches.Add([pscustomobject]@{ identity = $identity; process = $child })
                return $launch
            }
            function script:Get-LaptopTrialObservedProcess([int] $ProcessId, [string] $PackageHash) {
                if ($script:fixtureFault -eq 'identity' -and $script:fixtureAdmitting) {
                    $child = [Diagnostics.Process]::GetProcessById($ProcessId)
                    [void] $child.Handle
                    $script:fixtureRejectedChildren.Add($child)
                    Refuse-LaptopTrial 'ProcessIdentityUnavailable'
                }
                & $script:fixtureOriginalObservation $ProcessId $PackageHash
            }
            function script:Stop-LaptopTrialCreatedProcess($Process) {
                if ($null -ne $Process -and $script:fixtureRefuseCleanup) { Refuse-LaptopTrial 'FailedStartCleanupRefused' }
                & $script:fixtureOriginalCleanup $Process
            }
            function script:Write-LaptopTrialProtectedJson([string] $Path, $Value, [switch] $CreateOnly) {
                $isReceipt = $Value.PSObject.Properties['launchIntent'] -and $null -eq $Value.launchIntent
                if (($script:fixtureFault -eq 'first-receipt' -and (Split-Path -Leaf $Path) -eq 'initialize.bin') -or
                    ($script:fixtureFault -eq 'initialize' -and (Split-Path -Leaf $Path) -eq 'state.bin') -or
                    ($script:fixtureFault -eq 'reservation' -and (Split-Path -Leaf (Split-Path -Parent $Path)) -eq 'LaptopTrialOrigins') -or
                    ($script:fixtureFault -eq 'desktop' -and $isReceipt -and $null -ne $Value.desktopProcess) -or
                    ($script:fixtureFault -eq 'host' -and $isReceipt -and $null -ne $Value.hostProcess)) {
                    Refuse-LaptopTrial 'InjectedWriteFailure'
                }
                & $script:fixtureOriginalWrite $Path $Value -CreateOnly:$CreateOnly
            }
            function script:Publish-LaptopTrialPreparation($StagingRoot, $StateRoot) {
                if ($script:fixtureFault -in @('before-publish', 'publication-collision')) {
                    $script:fixtureStaged = Read-LaptopTrialProtectedJson (Join-Path $StagingRoot 'initialize.bin')
                    $script:fixtureStagingRoot = $StagingRoot
                }
                if ($script:fixtureFault -eq 'before-publish') {
                    [IO.File]::WriteAllText((Join-Path $StagingRoot 'unexpected.txt'), 'leave unexpected content alone')
                    # Hold the valid receipt open without delete sharing to
                    # leave the same inert sibling a hard interruption can leave.
                    $script:fixtureStageLock = [IO.FileStream]::new((Join-Path $StagingRoot 'initialize.bin'), 'Open', 'Read', 'Read')
                    throw [IO.IOException]::new('Injected directory publication failure')
                }
                if ($script:fixtureFault -eq 'publication-collision') {
                    New-LaptopTrialPrivateDirectory $StateRoot
                    [IO.File]::WriteAllText((Join-Path $StateRoot 'unowned.txt'), 'preserve the competing directory')
                }
                & $script:fixtureOriginalPreparationPublish $StagingRoot $StateRoot
            }
            function script:Publish-LaptopTrialInitialState($PendingPath, $StatePath) {
                if ($script:fixtureFault -eq 'initialize') { Refuse-LaptopTrial 'InjectedWriteFailure' }
                & $script:fixtureOriginalPublish $PendingPath $StatePath
            }
        } $exe $childScript

        # Test the first durable admission separately from the subsequent
        # reservation and state-file promotion edges.
        $blockedParent = Join-Path $ScratchRoot 'blocked-parent'
        [IO.File]::WriteAllText($blockedParent, 'fixture blocks directory creation')
        $firstRoot = Join-Path $blockedParent 'profile'
        $config.origin = 'https://localhost:50445'
        [IO.File]::WriteAllText($configPath, ($config | ConvertTo-Json))
        $firstOrigin = & $Module { param($origin) Get-LaptopTrialOriginPath $origin } $config.origin
        Refuses-LaptopTrialRecovery { Initialize-LaptopTrial $PackageRoot $firstRoot $configPath } 'InitializationAdmissionFailed' 'a real directory creation failure is reported before admission'
        Check (-not (Test-Path -LiteralPath $firstRoot) -and -not (Test-Path -LiteralPath $firstOrigin)) 'directory creation failure leaves no profile or reservation'
        [IO.File]::Move($blockedParent, $blockedParent + '.fixture')
        $result = Initialize-LaptopTrial $PackageRoot $firstRoot $configPath
        Check ($result.status -ceq 'PREPARED') 'Initialize retries the same path after fixing directory creation'

        $firstRoot = Join-Path $ScratchRoot 'first-receipt'
        $config.origin = 'https://localhost:50446'
        [IO.File]::WriteAllText($configPath, ($config | ConvertTo-Json))
        $firstOrigin = & $Module { param($origin) Get-LaptopTrialOriginPath $origin } $config.origin
        & $Module { $script:fixtureFault = 'first-receipt' }
        foreach ($attempt in 1, 2) {
            Refuses-LaptopTrialRecovery { Initialize-LaptopTrial $PackageRoot $firstRoot $configPath } 'InitializationAdmissionFailed' ('first receipt write failure is reported on attempt ' + $attempt)
            Check (-not (Test-Path -LiteralPath $firstRoot) -and -not (Test-Path -LiteralPath $firstOrigin)) 'first receipt write failure leaves no profile or reservation'
        }
        Check (@(Get-ChildItem -LiteralPath $ScratchRoot -Filter '.mydmsvn-initialize-*' -Directory -Force).Count -eq 0) 'failed first receipt leaves no owned staging files after normal cleanup'
        & $Module { $script:fixtureFault = '' }
        $result = Initialize-LaptopTrial $PackageRoot $firstRoot $configPath
        Check ($result.status -ceq 'PREPARED') 'Initialize retries the same path after first receipt writes recover'

        $firstRoot = Join-Path $ScratchRoot 'before-publication'
        $config.origin = 'https://localhost:50447'
        [IO.File]::WriteAllText($configPath, ($config | ConvertTo-Json))
        $firstOrigin = & $Module { param($origin) Get-LaptopTrialOriginPath $origin } $config.origin
        & $Module { $script:fixtureFault = 'before-publish' }
        Refuses-LaptopTrialRecovery { Initialize-LaptopTrial $PackageRoot $firstRoot $configPath } 'InitializationAdmissionFailed' 'profile publication failure after the first durable write is reported'
        $staged = & $Module { $script:fixtureStaged }
        $stagedRoot = & $Module { $script:fixtureStagingRoot }
        Check ($staged.stateRoot -ceq $firstRoot -and -not (Test-Path -LiteralPath $firstRoot) -and -not (Test-Path -LiteralPath $firstOrigin)) 'a readable staged receipt is bound to the chosen root and leaves the profile and reservation unpublished'
        $unexpected = Join-Path $stagedRoot 'unexpected.txt'
        $stagedReceipt = Join-Path $stagedRoot 'initialize.bin'
        $stagedHash = (Get-FileHash -LiteralPath $stagedReceipt).Hash
        Check ([IO.File]::ReadAllText($unexpected) -ceq 'leave unexpected content alone') 'staging cleanup preserves an unexpected child'
        & $Module { $script:fixtureFault = ''; $script:fixtureStageLock.Dispose(); $script:fixtureStageLock = $null }
        $result = Initialize-LaptopTrial $PackageRoot $firstRoot $configPath
        $newReceipt = Read-LaptopTrialProtectedJson (Join-Path $firstRoot 'state.bin')
        Check ($result.status -ceq 'PREPARED' -and $newReceipt.instanceId -cne $staged.instanceId -and
            (Get-FileHash -LiteralPath $stagedReceipt).Hash -ceq $stagedHash -and (Test-Path -LiteralPath $unexpected)) 'retry ignores the original unpublished receipt and preserves the sibling'

        $firstRoot = Join-Path $ScratchRoot 'publication-collision'
        $config.origin = 'https://localhost:50448'
        [IO.File]::WriteAllText($configPath, ($config | ConvertTo-Json))
        $firstOrigin = & $Module { param($origin) Get-LaptopTrialOriginPath $origin } $config.origin
        & $Module { $script:fixtureFault = 'publication-collision' }
        Refuses-LaptopTrialRecovery { Initialize-LaptopTrial $PackageRoot $firstRoot $configPath } 'InitializationAdmissionFailed' 'directory publication refuses a destination created by a competing operation'
        $unowned = Join-Path $firstRoot 'unowned.txt'
        Check ([IO.File]::ReadAllText($unowned) -ceq 'preserve the competing directory' -and -not (Test-Path -LiteralPath $firstOrigin) -and
            -not (Test-Path -LiteralPath (Join-Path $firstRoot 'state.bin')) -and -not (Test-Path -LiteralPath (Join-Path $firstRoot 'initialize.bin'))) 'the competing directory is untouched and cannot become a runnable profile'
        & $Module { $script:fixtureFault = '' }
        Refuses-LaptopTrialRecovery { Initialize-LaptopTrial $PackageRoot $firstRoot $configPath } 'InitializationOwnershipUnproven' 'retry refuses the unproven competing directory'
        [IO.Directory]::Move($firstRoot, $firstRoot + '.fixture')
        $result = Initialize-LaptopTrial $PackageRoot $firstRoot $configPath
        Check ($result.status -ceq 'PREPARED' -and (Test-Path -LiteralPath (Join-Path ($firstRoot + '.fixture') 'unowned.txt'))) 'retry works once the test-owned competing directory is moved aside intact'

        $config.origin = $Configuration.origin
        [IO.File]::WriteAllText($configPath, ($config | ConvertTo-Json))
        $stateRoot = Join-Path $ScratchRoot 'retry-initialize'
        $pendingPath = Join-Path $stateRoot 'initialize.bin'
        $statePath = Join-Path $stateRoot 'state.bin'
        & $Module { $script:fixtureFault = 'initialize' }
        Refuses-LaptopTrialRecovery { Initialize-LaptopTrial $PackageRoot $stateRoot $configPath } 'InjectedWriteFailure' 'Initialize refuses a failed final state write'
        Refuses-LaptopTrialRecovery { Test-LaptopTrial $PackageRoot $stateRoot } 'InitializationIncomplete' 'Verify distinguishes a recognized incomplete initialization'
        $pending = Read-LaptopTrialProtectedJson $pendingPath
        $originPath = & $Module { param($origin) Get-LaptopTrialOriginPath $origin } $config.origin
        $reservationHash = (Get-FileHash -LiteralPath $originPath).Hash
        $pfxHash = (Get-FileHash -LiteralPath (Join-Path $stateRoot 'host.pfx')).Hash
        $audit = Join-Path $stateRoot 'audit\security.jsonl'
        [IO.File]::WriteAllText($audit, 'fixture data to retain')
        $auditHash = (Get-FileHash -LiteralPath $audit).Hash
        Refuses-LaptopTrialRecovery { Initialize-LaptopTrial $PackageRoot $stateRoot $configPath } 'InjectedWriteFailure' 'Initialize refuses a repeated final state write failure'
        Check (-not (Test-Path -LiteralPath $statePath)) 'repeated commit failure leaves initialization incomplete'

        & $Module { $script:fixtureFault = '' }
        & icacls.exe $pendingPath /grant '*S-1-5-32-545:(R)' | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'TEST FAIL: failed to broaden initialization receipt DACL' }
        Refuses-LaptopTrialRecovery { Initialize-LaptopTrial $PackageRoot $stateRoot $configPath } 'PrivateAclRequired' 'recovery refuses a real unsafe initialization receipt DACL'
        & icacls.exe $pendingPath /remove:g '*S-1-5-32-545' | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'TEST FAIL: failed to restore initialization receipt DACL' }
        $lockedReceipt = [IO.FileStream]::new($pendingPath, 'Open', 'Read', 'Read')
        try {
            Refuses-LaptopTrialRecovery { Initialize-LaptopTrial $PackageRoot $stateRoot $configPath } 'InitializationStateWriteFailed' 'a real filesystem sharing violation safely blocks final state promotion'
        } finally { $lockedReceipt.Dispose() }
        $config.superuserUsername = 'different-user'
        [IO.File]::WriteAllText($configPath, ($config | ConvertTo-Json))
        Refuses-LaptopTrialRecovery { Initialize-LaptopTrial $PackageRoot $stateRoot $configPath } 'InitializationConfigurationChanged' 'recovery refuses a changed configuration'
        $config.superuserUsername = $Configuration.superuserUsername
        [IO.File]::WriteAllText($configPath, ($config | ConvertTo-Json))
        $result = Initialize-LaptopTrial $PackageRoot $stateRoot $configPath
        Check ($result.status -ceq 'PREPARED' -and -not (Test-Path -LiteralPath $pendingPath)) 'Initialize promotes the pending profile after the fault is corrected'
        $finished = Read-LaptopTrialProtectedJson $statePath
        Check ($finished.instanceId -ceq $pending.instanceId -and $finished.jwtKey -ceq $pending.jwtKey) 'retry keeps the exact instance and signing identity'
        Check ($finished.database.deploymentEpoch -ceq $pending.database.deploymentEpoch) 'retry retains database epoch'
        Check ((Get-FileHash -LiteralPath $audit).Hash -ceq $auditHash) 'retry keeps existing audit bytes'
        Check ((Get-FileHash -LiteralPath (Join-Path $stateRoot 'host.pfx')).Hash -ceq $pfxHash) 'retry keeps existing certificate bytes'
        Check ((Get-FileHash -LiteralPath $originPath).Hash -ceq $reservationHash) 'retry keeps the original reservation'
        Refuses-LaptopTrialRecovery { Initialize-LaptopTrial $PackageRoot $stateRoot $configPath } 'StateAlreadyExists' 'Initialize refuses an already valid complete profile'

        $unproven = Join-Path $ScratchRoot 'unproven'
        New-LaptopTrialPrivateDirectory $unproven
        Refuses-LaptopTrialRecovery { Initialize-LaptopTrial $PackageRoot $unproven $configPath } 'InitializationOwnershipUnproven' 'private directory ACL alone cannot establish initialization ownership'
        $newRoot = Join-Path $ScratchRoot 'cannot-reuse-origin'
        Refuses-LaptopTrialRecovery { Initialize-LaptopTrial $PackageRoot $newRoot $configPath } 'OriginAlreadyReserved' 'another state root cannot reuse a reservation'
        Check (-not (Test-Path -LiteralPath $newRoot)) 'origin collision leaves no new profile'

        $config.origin = 'https://localhost:' + ([Net.IPEndPoint] $ports[1].LocalEndpoint).Port
        [IO.File]::WriteAllText($configPath, ($config | ConvertTo-Json))
        $readyRoot = Join-Path $ScratchRoot 'ready-recovery'
        $readyPath = Join-Path $readyRoot 'state.bin'
        & $Module { $script:fixtureFault = 'reservation' }
        Refuses-LaptopTrialRecovery { Initialize-LaptopTrial $PackageRoot $readyRoot $configPath } 'InjectedWriteFailure' 'Initialize refuses before reservation is written'
        Check (-not (Test-Path -LiteralPath $readyPath)) 'failed reservation leaves no runnable state'
        & $Module { $script:fixtureFault = '' }
        $result = Initialize-LaptopTrial $PackageRoot $readyRoot $configPath
        Check ($result.status -ceq 'PREPARED') 'Initialize can retry a failed reservation'

        & $Module { $script:fixtureDatabase.version = '15.current'; $script:fixtureDatabase.edition = 'current edition' }
        $result = Test-LaptopTrial $PackageRoot $readyRoot
        Check ($result.sqlVersion -ceq '15.current' -and $result.sqlEdition -ceq 'current edition') 'Verify reports current SQL version and edition'
        & $Module { $script:fixtureUnavailable = $true }
        Refuses-LaptopTrialRecovery { Test-LaptopTrial $PackageRoot $readyRoot } 'DatabaseNotPrepared' 'Verify refuses an unavailable SQL observation'
        & $Module { $script:fixtureUnavailable = $false; $script:fixtureEpoch = $script:fixtureDatabase.deploymentEpoch; $script:fixtureDatabase.deploymentEpoch = [Guid]::NewGuid().ToString('D') }
        Refuses-LaptopTrialRecovery { Test-LaptopTrial $PackageRoot $readyRoot } 'OriginDatabaseBindingMismatch' 'Verify refuses a changed database epoch'
        & $Module { $script:fixtureDatabase.deploymentEpoch = $script:fixtureEpoch }

        & $Module { $script:fixtureFault = 'identity' }
        Refuses-LaptopTrialRecovery { Start-LaptopTrial $PackageRoot $readyRoot -NoDesktop } 'ProcessIdentityUnavailable' 'Start refuses a just-created Host when identity capture fails'
        $rejected = @(& $Module { $script:fixtureRejectedChildren.ToArray() })
        Check ($rejected.Count -eq 1 -and $rejected[0].WaitForExit(3000)) 'the original Host handle permits rollback after failed identity capture'

        & $Module { $script:fixtureFault = 'host' }
        Refuses-LaptopTrialRecovery { Start-LaptopTrial $PackageRoot $readyRoot -NoDesktop } 'ProcessReceiptWriteFailed' 'Start reports the Host receipt write failure'
        $launches = @(& $Module { $script:fixtureLaunches.ToArray() })
        Check ($launches.Count -eq 1 -and $launches[0].process.WaitForExit(3000)) 'Host created by this failed Start is stopped'
        $logs = @(Get-ChildItem -LiteralPath (Join-Path $readyRoot 'logs') -Filter '*.log')
        Check ($logs.Count -eq 4) 'both Host admission failures retain their stdout and stderr logs'
        Refuses-LaptopTrialRecovery { Test-LaptopTrial $PackageRoot $readyRoot } 'LaunchRecoveryRequired' 'Verify refuses while a launch receipt is unresolved'

        & $Module { $script:fixtureFault = '' }
        $hostResult = Start-LaptopTrial $PackageRoot $readyRoot -NoDesktop
        Check ($hostResult.status -ceq 'READY') 'retry starts one Host after reconciling the rolled-back launch'
        $saved = Read-LaptopTrialProtectedJson $readyPath
        $launches = @(& $Module { $script:fixtureLaunches.ToArray() })
        Check ($launches.Count -eq 2 -and $saved.hostProcess.pid -eq $launches[1].identity.pid) 'retry saves ownership of one live Host'
        $hostChild = $launches[1].process

        & $Module { $script:fixtureFault = 'identity' }
        Refuses-LaptopTrialRecovery { Start-LaptopTrial $PackageRoot $readyRoot } 'ProcessIdentityUnavailable' 'Start refuses a just-created Desktop when identity capture fails'
        $rejected = @(& $Module { $script:fixtureRejectedChildren.ToArray() })
        Check ($rejected.Count -eq 2 -and $rejected[1].WaitForExit(3000) -and -not $hostChild.HasExited) 'the original Desktop handle permits rollback and preserves the existing Host'

        & $Module { $script:fixtureFault = 'desktop' }
        Refuses-LaptopTrialRecovery { Start-LaptopTrial $PackageRoot $readyRoot } 'ProcessReceiptWriteFailed' 'Start reports the Desktop receipt write failure'
        $launches = @(& $Module { $script:fixtureLaunches.ToArray() })
        Check ($launches.Count -eq 3 -and $launches[2].process.WaitForExit(3000)) 'Desktop created by the failed Start is stopped'
        Check (-not $hostChild.HasExited) 'the preexisting Host survives Desktop receipt failure'

        & $Module { $script:fixtureRefuseCleanup = $true }
        Refuses-LaptopTrialRecovery { Start-LaptopTrial $PackageRoot $readyRoot } 'FailedStartCleanupRefused' 'Start refuses READY when it cannot roll back a just-launched Desktop'
        $launches = @(& $Module { $script:fixtureLaunches.ToArray() })
        $remaining = $launches[-1]
        Check ($launches.Count -eq 4 -and -not $remaining.process.HasExited) 'interrupted Start leaves one identifiable Desktop'
        Refuses-LaptopTrialRecovery { Start-LaptopTrial $PackageRoot $readyRoot } 'ProcessReceiptWriteFailed' 'retry refuses while receipt writes still fail'
        Check ((& $Module { $script:fixtureLaunches.Count }) -eq 4) 'failed recovery attempt starts no duplicate'
        & $Module { $script:fixtureFault = ''; $script:fixtureRefuseCleanup = $false }
        $result = Start-LaptopTrial $PackageRoot $readyRoot
        $saved = Read-LaptopTrialProtectedJson $readyPath
        Check ($result.status -ceq 'READY' -and $saved.desktopProcess.pid -eq $remaining.identity.pid -and -not $remaining.process.HasExited) 'retry adopts the exactly matched live Desktop'
        Check ((& $Module { $script:fixtureLaunches.Count }) -eq 4 -and -not $hostChild.HasExited) 'recovery leaves the existing Host and Desktop running without duplicates'
        Check (-not $unrelated.HasExited -and $saved.desktopProcess.pid -ne $unrelated.Id) 'recovery skips a separate child using the same executable without the exact marker'
    } finally {
        foreach ($port in $ports) { $port.Stop() }
        if ($null -ne $unrelated) {
            try {
                if (-not $unrelated.HasExited) { $unrelated.Kill(); [void] $unrelated.WaitForExit(5000) }
            } finally { $unrelated.Dispose() }
        }
        & $Module {
            if ($null -ne (Get-Variable -Name fixtureStageLock -Scope Script -ErrorAction SilentlyContinue) -and $null -ne $script:fixtureStageLock) {
                $script:fixtureStageLock.Dispose()
            }
            if ($null -ne (Get-Variable -Name fixtureLaunches -Scope Script -ErrorAction SilentlyContinue)) {
                $children = @($script:fixtureLaunches | ForEach-Object process) + $script:fixtureRejectedChildren.ToArray()
                foreach ($child in $children) {
                    try {
                        if (-not $child.HasExited) { $child.Kill(); [void] $child.WaitForExit(5000) }
                    } finally { $child.Dispose() }
                }
            }
        }
        $env:LOCALAPPDATA = $previousAppData
        if ($null -ne $cert) {
            $store.Remove($cert)
            Remove-Item -LiteralPath ('Cert:\CurrentUser\My\' + $cert.Thumbprint) -DeleteKey -Force
            $cert.Dispose()
        }
        $store.Dispose()
    }
}
