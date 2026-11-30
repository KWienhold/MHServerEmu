# Starts a test server without a window, feeds it console commands with delays and saves the console output.
# Usage: .\Run-ConsoleTest.ps1 -ServerDir <dir with MHServerEmu.exe> -Steps @("wait 40", "!bot spawn Wolverine Midtown 30", "wait 30", "!server status")
# -TimeScale 4 lets server time run 4x faster (1 to 10): "wait" steps stay in real seconds, so "wait 60" covers 4 game minutes.
# Server startup (loading the game data) does not get faster. Never use it with real clients connected.
param(
    [Parameter(Mandatory)] [string] $ServerDir,
    [Parameter(Mandatory)] [string[]] $Steps,
    [string] $OutFile = (Join-Path $env:TEMP "mhserveremu_console_test.log"),
    [double] $TimeScale = 1
)

$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = Join-Path $ServerDir "MHServerEmu.exe"
$psi.WorkingDirectory = $ServerDir
$psi.UseShellExecute = $false
$psi.CreateNoWindow = $true
$psi.RedirectStandardInput = $true
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardError = $true
if ($TimeScale -ne 1) { $psi.EnvironmentVariables["MHSERVEREMU_TIME_SCALE"] = $TimeScale.ToString([System.Globalization.CultureInfo]::InvariantCulture) }

$process = New-Object System.Diagnostics.Process
$process.StartInfo = $psi
$output = New-Object System.Collections.Concurrent.ConcurrentQueue[string]
$handler = { if ($null -ne $EventArgs.Data) { $Event.MessageData.Enqueue($EventArgs.Data) } }
$outEvent = Register-ObjectEvent -InputObject $process -EventName OutputDataReceived -Action $handler -MessageData $output
$errEvent = Register-ObjectEvent -InputObject $process -EventName ErrorDataReceived -Action $handler -MessageData $output

[void]$process.Start()
$process.BeginOutputReadLine()
$process.BeginErrorReadLine()

# Windows PowerShell writes a BOM in front of the first line sent to stdin, so send an empty line first to absorb it.
$process.StandardInput.WriteLine("")
$process.StandardInput.Flush()

try {
    foreach ($step in $Steps) {
        if ($process.HasExited) { break }
        if ($step -match '^wait (\d+)$') { Start-Sleep -Seconds ([int]$Matches[1]); continue }
        $output.Enqueue(">>> $step")
        $process.StandardInput.WriteLine($step)
        $process.StandardInput.Flush()
    }
}
finally {
    if (-not $process.HasExited) {
        $process.StandardInput.WriteLine("!server shutdown")
        $process.StandardInput.Flush()
        if (-not $process.WaitForExit(30000)) { $process.Kill() }
    }
    Start-Sleep -Milliseconds 500
    Unregister-Event -SourceIdentifier $outEvent.Name
    Unregister-Event -SourceIdentifier $errEvent.Name
    $lines = New-Object System.Collections.Generic.List[string]
    $line = $null
    while ($output.TryDequeue([ref]$line)) { $lines.Add($line) }
    Set-Content -Path $OutFile -Value $lines -Encoding utf8
    Write-Output "Exit code: $($process.ExitCode), $($lines.Count) lines written to $OutFile"
}
