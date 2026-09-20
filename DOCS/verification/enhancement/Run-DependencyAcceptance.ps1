#requires -Version 7.0
[CmdletBinding()]
param([ValidateSet('Debug','Release')][string]$Configuration = 'Debug')
. (Join-Path $PSScriptRoot 'Run-CrashAcceptance.ps1') -Configuration $Configuration -FunctionsOnly
Write-ReliabilityStarted $summaryRoot 'dependency'
$results = @()
$other = if ($Configuration -eq 'Debug') {'Release'} else {'Debug'}
foreach ($mode in @('debugger-conflict','wrong-build','helper-killed','helper-access-denied')) {
    $directory = Join-Path $privateRoot $mode
    [void][IO.Directory]::CreateDirectory($directory)
    $probe = $null; $monitor = $null; $second = $null
    try {
        if ($mode -eq 'helper-access-denied') {
            $denied = Join-Path $directory 'denied-helper.exe'
            Copy-Item -LiteralPath (Join-Path (Split-Path $hostDll) 'SqlXmlAnalyzer.CrashHost.exe') -Destination $denied
            $acl = Get-Acl -LiteralPath $denied
            $user = [Security.Principal.WindowsIdentity]::GetCurrent().User
            $deny = [Security.AccessControl.FileSystemAccessRule]::new($user, [Security.AccessControl.FileSystemRights]::ExecuteFile, [Security.AccessControl.AccessControlType]::Deny)
            $acl.AddAccessRule($deny)
            Set-Acl -LiteralPath $denied -AclObject $acl
            try {
                $probe = Start-Captured 'dotnet' @($probeDll, 'normal', $directory, $denied)
                $code = Finish-Captured $probe (Join-Path $directory 'probe')
                $errorText = Get-Content (Join-Path $directory 'probe.stderr.txt') -Raw
                $passed = $code -eq 4 -and $errorText -match 'CRASH_HELPER_UNAVAILABLE' -and $errorText -match 'Win32Exception'
            } finally { $acl.RemoveAccessRuleSpecific($deny); Set-Acl -LiteralPath $denied -AclObject $acl }
        } elseif ($mode -eq 'wrong-build') {
            $wrongHelper = Join-Path $repository "src/SqlXmlAnalyzer.CrashHost/bin/$other/net8.0/SqlXmlAnalyzer.CrashHost.exe"
            $probe = Start-Captured 'dotnet' @($probeDll, 'normal', $directory, $wrongHelper)
            $code = Finish-Captured $probe (Join-Path $directory 'probe')
            $errorText = Get-Content (Join-Path $directory 'probe.stderr.txt') -Raw
            $passed = $code -eq 4 -and $errorText -match 'CRASH_HELPER_UNAVAILABLE'
        } elseif ($mode -eq 'helper-killed') {
            $helper = Join-Path (Split-Path $hostDll) 'SqlXmlAnalyzer.CrashHost.exe'
            $probe = Start-Captured 'dotnet' @($probeDll, 'forced', $directory, $helper)
            Wait-File (Join-Path $directory 'probe.ready') $probe.process
            $incident = Get-Content (Join-Path $directory 'session-path.txt') -Raw
            $ready = Get-Content (Join-Path $incident 'ready.json') -Raw | ConvertFrom-Json
            $ownedHelper = [Diagnostics.Process]::GetProcessById($ready.HelperProcessId)
            try { $ownedHelper.Kill(); $ownedHelper.WaitForExit(5000) | Out-Null } finally { $ownedHelper.Dispose() }
            $code = Finish-Captured $probe (Join-Path $directory 'probe')
            $passed = $code -ne 0 -and -not (Test-Path (Join-Path $incident 'completed.json')) -and -not (Test-Path (Join-Path $incident 'process.dmp'))
        } else {
            $probe = Start-Captured 'dotnet' @($probeDll, 'normal', $directory)
            Wait-File (Join-Path $directory 'probe.ready') $probe.process
            $arguments = @($hostDll, 'watch-v1', "$($probe.process.Id)", "$($probe.process.StartTime.ToUniversalTime().Ticks)")
            $monitor = Start-Captured 'dotnet' ($arguments + $directory)
            Wait-File (Join-Path $directory 'ready.json') $monitor.process
            $second = Start-Captured 'dotnet' ($arguments + (Join-Path $directory 'second'))
            $secondCode = Finish-Captured $second (Join-Path $directory 'second-monitor')
            [IO.File]::WriteAllText((Join-Path $directory 'go'), 'go')
            $code = Finish-Captured $probe (Join-Path $directory 'probe')
            $monitorCode = Finish-Captured $monitor (Join-Path $directory 'monitor')
            $passed = $secondCode -ne 0 -and $code -eq 0 -and $monitorCode -eq 0 -and -not (Test-Path (Join-Path $directory 'process.dmp'))
        }
        $results += @{mode=$mode;status=$(if($passed){'Passed'}else{'Failed'});exitCode=$code;privateEvidence=$directory}
        Write-Host "$Configuration dependency $mode : $($results[-1].status)"
    }
    catch { $results += @{mode=$mode;status='Failed';error=$_.Exception.Message;privateEvidence=$directory} }
    finally {
        # End the disposable target before an attached debugger on a failed test.
        foreach($child in @($probe,$second,$monitor)) { if($null -ne $child){if(-not $child.process.HasExited){$child.process.Kill($true)};$child.process.Dispose()} }
    }
}
Assert-ReliabilityBinding $evidenceBinding $Configuration
@{schemaVersion=2;binding=$evidenceBinding;task='ENH-F04/F06';configuration=$Configuration;cases=$results} | ConvertTo-Json -Depth 10 |
    Set-Content (Join-Path $summaryRoot 'dependency-acceptance.json') -Encoding utf8
Write-Host "Evidence: $summaryRoot"
if (@($results|Where-Object status -ne 'Passed').Count) {exit 1}
exit 0
