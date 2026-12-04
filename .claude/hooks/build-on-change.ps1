# Claude Code "Stop" hook: when Claude finishes a turn and anything under src\ changed since the
# last build, build the Release exe (which lands in Release\ReformatTool.exe).
# If the build fails, Claude is sent back to fix it (once, to avoid loops).
# Output is JSON on stdout, as Claude Code expects.

$ErrorActionPreference = 'Stop'
$repo    = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$project = Join-Path $repo 'src\ReformatTool\ReformatTool.csproj'
$exe     = Join-Path $repo 'Release\ReformatTool.exe'
$stamp   = Join-Path $repo 'src\ReformatTool\obj\hook-build.stamp'

function Write-HookResult($result) {
    [Console]::Out.Write(($result | ConvertTo-Json -Compress))
    exit 0
}

# Hook input tells us if Claude is already continuing because of this hook.
$stopHookActive = $false
try {
    $raw = [Console]::In.ReadToEnd()
    if ($raw) { $stopHookActive = [bool](($raw | ConvertFrom-Json).stop_hook_active) }
} catch { }

# --- anything changed since the last build? (a fingerprint of every source file, so edits,
#     additions and deletions all count) ---
$srcRoot = Join-Path $repo 'src'
$lines = Get-ChildItem -LiteralPath $srcRoot -Recurse -File -Force |
    Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' } |
    ForEach-Object { '{0}|{1}|{2}' -f $_.FullName.Substring($srcRoot.Length), $_.Length, $_.LastWriteTimeUtc.Ticks } |
    Sort-Object
$sha = [System.Security.Cryptography.SHA1]::Create()
$fingerprint = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes(($lines -join "`n")))) -replace '-', ''
$lastFingerprint = if (Test-Path -LiteralPath $stamp) { (Get-Content -LiteralPath $stamp -Raw).Trim() } else { '' }
if ((Test-Path -LiteralPath $exe) -and $fingerprint -eq $lastFingerprint) { exit 0 }

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    Write-HookResult @{ systemMessage = 'Auto-build skipped: the .NET SDK (dotnet) is not installed.' }
}

# --- build ---
$output = & dotnet build $project -c Release -nologo -v quiet 2>&1 | Out-String
if ($LASTEXITCODE -eq 0) {
    New-Item -ItemType Directory -Path (Split-Path $stamp) -Force | Out-Null
    Set-Content -LiteralPath $stamp -Value $fingerprint -Encoding ASCII
    Write-HookResult @{ systemMessage = "Auto-build OK: $exe" }
}

$errors = @($output -split "`r?`n" | Where-Object { $_ -match ': error ' } | ForEach-Object { $_.Trim() } | Select-Object -Unique -First 20)
$details = if ($errors.Count) { $errors -join "`n" } else { ($output.Trim() -split "`r?`n" | Select-Object -Last 20) -join "`n" }

# The exe is open somewhere, so it can't be replaced: that's for the user, not a code problem.
if ($output -match 'being used by another process') {
    Write-HookResult @{ systemMessage = "Auto-build couldn't replace $exe because it's open. Close Reformat Tool and the next build will update it." }
}

if ($stopHookActive) {
    Write-HookResult @{ systemMessage = "Auto-build is still failing:`n$details" }
}
Write-HookResult @{
    decision = 'block'
    reason   = "The automatic Release build failed. Fix these errors (the build reruns when you finish):`n$details"
}
