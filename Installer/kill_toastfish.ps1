# Installer helper: stop only ToastFish.exe whose normalized ExecutablePath is exactly <AppDir>\ToastFish.exe.
# It never falls back to an image-name kill or CommandLine/Name matching.
# Exit: 0 = no target or every target verified absent after stop; 2 = invalid AppDir; 3 = CIM/path or post-stop presence verification failed; 4 = target remained running.
[CmdletBinding()]
param([string]$AppDir)

$ErrorActionPreference = 'Stop'

# Returns Present/Absent only after Get-Process completes without error. Only the cmdlet's exact
# not-found result means Absent; access-denied, throttling or any other query error is rethrown.
function Get-ProcessPresence {
    [CmdletBinding()]
    param([Parameter(Mandatory = $true)][int]$ProcessId)
    try {
        $found = @(Get-Process -Id $ProcessId -ErrorAction Stop)
    } catch {
        $category = $null
        try { $category = $_.CategoryInfo.Category } catch { }
        if (($category -eq [System.Management.Automation.ErrorCategory]::ObjectNotFound) -and
            ($_.FullyQualifiedErrorId -like 'NoProcessFoundForGivenId,*')) {
            return 'Absent'
        }
        throw
    }
    if (($found.Count -eq 0) -or ($null -eq $found[0])) {
        throw ('Get-Process returned no process and did not confirm PID ' + $ProcessId + ' is absent')
    }
    return 'Present'
}

if ([string]::IsNullOrWhiteSpace($AppDir)) {
    Write-Output 'INVALID_APPDIR'
    exit 2
}
try {
    if (-not [IO.Path]::IsPathRooted($AppDir)) {
        Write-Output 'INVALID_APPDIR'
        exit 2
    }
    $expected = [IO.Path]::GetFullPath([IO.Path]::Combine($AppDir, 'ToastFish.exe'))
} catch {
    Write-Output ('INVALID_APPDIR: ' + $_.Exception.Message)
    exit 2
}

try {
    $candidates = @(Get-CimInstance -ClassName Win32_Process -Filter "Name = 'ToastFish.exe'" -ErrorAction Stop)
} catch {
    Write-Output ('QUERY_FAILED: ' + $_.Exception.Message)
    exit 3
}

$targets = @()
$unverified = 0
foreach ($proc in $candidates) {
    try {
        $raw = [string]$proc.ExecutablePath
        if ([string]::IsNullOrWhiteSpace($raw)) { throw 'ExecutablePath is empty' }
        $actual = [IO.Path]::GetFullPath($raw.Trim())
        $procId = [int]$proc.ProcessId
        if ($procId -le 0) { throw 'ProcessId is invalid' }
    } catch {
        $unverified++
        Write-Output ('UNVERIFIED pid=' + $proc.ProcessId + ': ' + $_.Exception.Message)
        continue
    }
    if ([string]::Equals($actual, $expected, [StringComparison]::OrdinalIgnoreCase)) {
        $targets += [pscustomobject]@{ Id = $procId; Path = $actual }
    } else {
        Write-Output ('SKIP pid=' + $procId + ' path=' + $actual)
    }
}

$failed = $false
$verificationFailed = $false
foreach ($target in $targets) {
    $stopError = $null
    try {
        Stop-Process -Id $target.Id -Force -ErrorAction Stop
    } catch {
        $stopError = $_.Exception.Message
    }

    $presence = $null
    $targetVerifyFailed = $false
    try {
        $presence = Get-ProcessPresence -ProcessId $target.Id
    } catch {
        Write-Output ('VERIFY_FAILED pid=' + $target.Id + ': ' + $_.Exception.Message)
        $verificationFailed = $true
        continue
    }
    if (($presence -eq 'Present') -and ($null -ne $stopError)) {
        Write-Output ('STOP_FAILED pid=' + $target.Id + ': ' + $stopError)
        $failed = $true
    }
    for ($i = 0; ($i -lt 50) -and ($presence -eq 'Present'); $i++) {
        Start-Sleep -Milliseconds 200
        try {
            $presence = Get-ProcessPresence -ProcessId $target.Id
        } catch {
            Write-Output ('VERIFY_FAILED pid=' + $target.Id + ': ' + $_.Exception.Message)
            $verificationFailed = $true
            $targetVerifyFailed = $true
            break
        }
    }
    if ($targetVerifyFailed) { continue }
    if ($presence -eq 'Present') {
        Write-Output ('STILL_RUNNING pid=' + $target.Id)
        $failed = $true
    } else {
        Write-Output ('STOPPED pid=' + $target.Id + ' path=' + $target.Path)
    }
}

if ($unverified -gt 0) {
    Write-Output ('METADATA_FAILED count=' + $unverified)
    exit 3
}
if ($verificationFailed) {
    Write-Output 'VERIFY_INCOMPLETE: a target stop could not be confirmed; no STOPPED result'
    exit 3
}
if ($failed) { exit 4 }
if ($targets.Count -eq 0) { Write-Output 'NO_TARGET' }
exit 0