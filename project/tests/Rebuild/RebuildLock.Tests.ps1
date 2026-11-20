Describe 'Same-clone rebuild ownership' -Tag 'WindowsOnly' {
    BeforeAll {
        $source = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
        $fixture = Join-Path $TestDrive 'clone/project'
        $scripts = Join-Path $fixture 'scripts'
        $output = Join-Path $TestDrive 'output'
        $temp = Join-Path $TestDrive 'temporary'
        $backup = Join-Path $TestDrive 'backups'
        New-Item -ItemType Directory -Path $scripts,$output,$temp,$backup -Force | Out-Null
        foreach ($name in 'rebuild-ai-usage-monitor','resolve-ai-usage-monitor-build-paths','copy-ai-usage-monitor-distribution-documents') {
            Copy-Item (Join-Path $source "scripts/$name.ps1") $scripts
        }
        foreach ($name in 'LICENSE','THIRD-PARTY-NOTICES.md','licenses') {
            Copy-Item (Join-Path $source $name) $fixture -Recurse
        }
        @'
param($Runtime,$OutputDir,$ManagedRoot,$BuildArtifactsRoot,[switch]$UseLegacyWpf)
Copy-AiUsageMonitorDistributionDocuments -ProjectRoot (Split-Path $PSScriptRoot) -OutputDir $OutputDir
$bytes = [byte[]]::new(128)
$bytes[60] = 64
$bytes[64] = 80
$bytes[65] = 69
$machine = if ($Runtime -eq 'win-x64') { 0x8664 } else { 0xaa64 }
[BitConverter]::GetBytes([uint16]$machine).CopyTo($bytes,68)
[IO.File]::WriteAllBytes((Join-Path $OutputDir 'AiUsageMonitor.App.exe'),$bytes)
'bridge' | Set-Content (Join-Path $OutputDir 'claude-statusline-bridge.ps1')
'@ | Set-Content (Join-Path $scripts 'publish-ai-usage-monitor.ps1')
        $runner = Join-Path $TestDrive 'runner.ps1'
        @'
param($Script,$Runtime,$Output,$Temp,$Backup,$Mode)
$ErrorActionPreference = 'Stop'
function dotnet {
    $global:LASTEXITCODE = 0
    if ($args[0] -ne 'restore') { return }
    $build = $args[[Array]::IndexOf($args,'--artifacts-path') + 1]
    New-Item -ItemType Directory -Path $build -Force | Out-Null
    'owned' | Set-Content (Join-Path $build 'active')
    if ($Mode -eq 'FailBuild') { throw 'SYNTHETIC_BUILD_FAILURE' }
    if ($Mode -eq 'Wait') {
        $deadline = [DateTime]::UtcNow.AddSeconds(30)
        while (-not (Test-Path (Join-Path $Temp 'continue'))) {
            if ([DateTime]::UtcNow -gt $deadline) { throw 'OWNER_WAIT_TIMEOUT' }
            Start-Sleep -Milliseconds 30
        }
    }
}
function Copy-Item($LiteralPath,$Destination,[switch]$Force,[switch]$Recurse) {
    if ($Mode -eq 'FailPromotion' -and $Destination.StartsWith($Output) -and
        $Destination.EndsWith('claude-statusline-bridge.ps1')) { throw 'SYNTHETIC_PROMOTION_FAILURE' }
    Microsoft.PowerShell.Management\Copy-Item -LiteralPath $LiteralPath -Destination $Destination -Force:$Force -Recurse:$Recurse
}
& $Script -Runtime $Runtime -OutputRoot $Output -TemporaryParent $Temp -BackupParent $Backup
'@ | Set-Content $runner
        function Start-FixtureRebuild($rid,$mode) {
            $info = [Diagnostics.ProcessStartInfo]::new((Get-Process -Id $PID).Path)
            $info.UseShellExecute = $false
            $info.RedirectStandardError = $true
            foreach ($arg in '-NoProfile','-File',$runner,(Join-Path $scripts 'rebuild-ai-usage-monitor.ps1'),$rid,$output,$temp,$backup,$mode) {
                $info.ArgumentList.Add($arg)
            }
            [Diagnostics.Process]::Start($info)
        }
        function Wait-FixtureRebuild($process) {
            if (-not $process.WaitForExit(45000)) { throw 'FIXTURE_TIMEOUT' }
            $process.StandardError.ReadToEnd()
        }
    }

    It 'protects the active build and releases the mutex after failures (<rid>)' -ForEach @(
        @{ rid = 'win-x64' }, @{ rid = 'win-arm64' }
    ) {
        $signal = Join-Path $temp 'continue'
        if (Test-Path $signal) { Remove-Item $signal }
        $owner = Start-FixtureRebuild $rid 'Wait'
        try {
            $deadline = [DateTime]::UtcNow.AddSeconds(15)
            do {
                $active = Get-ChildItem $temp -Recurse -Force -File -Filter active | Select-Object -First 1
                if ($active) { break }
                Start-Sleep -Milliseconds 50
            } until ([DateTime]::UtcNow -gt $deadline)
            $active | Should -Not -BeNullOrEmpty
            $hash = (Get-FileHash $active.FullName).Hash
            $second = Start-FixtureRebuild $rid 'Run'
            (Wait-FixtureRebuild $second) | Should -Match 'already running'
            $second.ExitCode | Should -Not -Be 0
            (Get-FileHash $active.FullName).Hash | Should -Be $hash
        } finally {
            'continue' | Set-Content $signal
            $errorText = Wait-FixtureRebuild $owner
        }
        $owner.ExitCode | Should -Be 0 -Because $errorText
        $failure = Start-FixtureRebuild $rid 'FailBuild'
        (Wait-FixtureRebuild $failure) | Should -Match 'SYNTHETIC_BUILD_FAILURE'
        $failure.ExitCode | Should -Not -Be 0
        $installed = Join-Path $output "AiUsageMonitorBuilds/ai-usage-monitor-$rid"
        # Seed an old layout and force the promotion to fail after deleting its obsolete file.
        'old' | Set-Content (Join-Path $installed 'obsolete.txt')
        Remove-Item (Join-Path $installed 'claude-statusline-bridge.ps1')
        function Get-FixtureHashes {
            @(Get-ChildItem $installed -File -Recurse | Sort-Object FullName | ForEach-Object {
                [IO.Path]::GetRelativePath($installed,$_.FullName) + ':' + (Get-FileHash $_.FullName).Hash
            }) -join '|'
        }
        $old = Get-FixtureHashes
        $promotion = Start-FixtureRebuild $rid 'FailPromotion'
        (Wait-FixtureRebuild $promotion) | Should -Match 'SYNTHETIC_PROMOTION_FAILURE'
        $promotion.ExitCode | Should -Not -Be 0
        (Get-FixtureHashes) | Should -Be $old
        $retry = Start-FixtureRebuild $rid 'Run'
        $errorText = Wait-FixtureRebuild $retry
        $retry.ExitCode | Should -Be 0 -Because $errorText
    }
}
