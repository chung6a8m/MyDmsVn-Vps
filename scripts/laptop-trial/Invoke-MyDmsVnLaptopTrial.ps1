# Run this script from an extracted published package. No source, SDK or SQL setup runs here.
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [ValidateSet('Initialize', 'Start', 'Stop', 'Resume', 'Verify')] [string] $Action,
    [Parameter(Mandatory)] [string] $StateRoot,
    [string] $ConfigurationPath,
    [switch] $NoDesktop,
    [switch] $DesktopSmoke
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
try {
    if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT -or -not [Environment]::Is64BitProcess) { throw 'LaptopTrial.WindowsX64Required' }
    if (($Action -eq 'Initialize') -ne (-not [string]::IsNullOrWhiteSpace($ConfigurationPath)) -or
        ($NoDesktop -and $Action -notin @('Start', 'Resume')) -or ($DesktopSmoke -and $Action -ne 'Verify')) { throw 'LaptopTrial.ArgumentsInvalid' }
    Import-Module (Join-Path $PSScriptRoot 'LaptopTrial.Runtime.psm1') -Force
    $StateRoot = [IO.Path]::GetFullPath($StateRoot).TrimEnd('\')
    $common = @{ PackageRoot = $PSScriptRoot; StateRoot = $StateRoot }
    $result = switch ($Action) {
        'Initialize' { Initialize-LaptopTrial @common -ConfigurationPath $ConfigurationPath }
        'Start' { Start-LaptopTrial @common -NoDesktop:$NoDesktop }
        'Resume' { Start-LaptopTrial @common -NoDesktop:$NoDesktop }
        'Stop' { Stop-LaptopTrial @common }
        'Verify' { Test-LaptopTrial @common -DesktopSmoke:$DesktopSmoke }
    }
    $result.action = $Action
    $result | ConvertTo-Json -Depth 4
} catch {
    $code = if ($_.Exception.Message -cmatch '^LaptopTrial\.[A-Za-z0-9]+$') { $_.Exception.Message } else { 'LaptopTrial.OperationFailed' }
    $notice = switch ($code) {
        'LaptopTrial.InitializationAdmissionFailed' { 'Restore access to the parent directory and retry Initialize with the same inputs. Preserve any existing directory at the selected state path for diagnosis.' }
        { $_ -in @('LaptopTrial.InitializationIncomplete', 'LaptopTrial.InitializationStateWriteFailed') } { 'Keep the private state and reservation. Correct the storage problem and rerun Initialize with the same configuration.' }
        { $_ -in @('LaptopTrial.ProcessReceiptWriteFailed', 'LaptopTrial.LaunchRecoveryRequired', 'LaptopTrial.FailedStartCleanupRefused') } { 'Keep the private state and logs. Restore private state access and retry Resume or Stop to reconcile process ownership.' }
        default { 'Retain the database, state and logs. Inspect the package instructions.' }
    }
    [ordered]@{ action = $Action; status = 'REFUSED'; code = $code; notice = $notice } | ConvertTo-Json
    exit 2
}
