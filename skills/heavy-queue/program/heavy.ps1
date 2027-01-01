# For a PowerShell script that holds the turn itself instead of being started by "heavy run". Dot-source it, then:
#   Enter-Heavy 'Shop: page checks'
#   try { ... } finally { Exit-Heavy }
# The turn belongs to this PowerShell process: when it ends in any way, the turn is free.
# Read into memory rather than loaded from the file, so that heavy.exe can be updated while scripts use it.
if (-not ('Heavy' -as [type])) { [void][Reflection.Assembly]::Load([IO.File]::ReadAllBytes((Join-Path $PSScriptRoot 'heavy.exe'))) }

function Enter-Heavy([Parameter(Mandatory)][string]$Name, [double]$WaitMinutes = 120, [double]$MinFreeGB = [Heavy]::MinFreeGB, [switch]$WithShell, [string]$Key, [double]$MinGpuGB = 4, [string]$Log, [ValidateSet('ordinary', 'measure')][string]$Kind) {
    # -WithShell: stop waiting when the shell that started this PowerShell ends
    # -Key, -MinGpuGB: README, "Side by side"; without -Key the environment variable HEAVY_KEY counts
    # -Log: a file that grows while the job works; the panel says when it stops growing
    # -Kind measure: README, "Measurements"; without -Kind the environment variable HEAVY_KIND counts
    $why = [Heavy]::Enter($Name, $WaitMinutes, $MinFreeGB, $WithShell, $Key, $MinGpuGB, $Log, $Kind)
    if ($why) { throw "heavy: nothing was run, gave up waiting ($why)" }
}

function Exit-Heavy { [Heavy]::Exit() }
