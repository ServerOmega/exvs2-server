<#
  make-server-release.ps1 - builds the EXVS2 server (matchmaker) release packages. Runs on the Windows PC (the .NET 9 SDK
  cross-publishes every target). No admin needed. Never uploads anything.

    powershell -ExecutionPolicy Bypass -File tools\release\make-server-release.ps1 -Version 0.7.1
    ... -Version 0.7.1 -Rid linux-x64,win-x64                 only some targets (default: all four)
    ... -Version 0.7.1 -Key "<path to the private .pem>"      also signs (sign-server-release.ps1)
    ... -Ref <commit>                                          build another committed ref (default HEAD)

  Targets and assets (all go into one SHA256SUMS, covered by one signature):
    linux-x64    exvs2-server-linux-x64.tar.gz     the auto-updater takes this one (Linux servers only)
    linux-arm64  exvs2-server-linux-arm64.tar.gz   the auto-updater takes this one on ARM Linux servers
    win-x64      exvs2-server-win-x64.zip          manual install on Windows (self-contained single-file exe, as the server runs there)
    win-arm64    exvs2-server-win-arm64.zip        manual install on Windows ARM
  The auto-updater only ever looks for its own exvs2-server-<linux rid>.tar.gz and ignores the Windows zips.

  Like tools/vps/deploy.sh it builds a COMMITTED ref in a throwaway git worktree, so uncommitted edits never ship.
  It refuses when -Version isn't the SemVer in Server-Infinite/Matchmaking/BuildInfo.cs at that ref (bump it and commit
  first: servers compare that number and never install the same or an older version), or when
  config/release/server-release-public-keys.txt has no key (the new build couldn't verify the release after it).
  Each package holds one top folder exvs2-server-<rid>/ (program files, BUILD_COMMIT, BUILD_VERSION; never
  Configurations/, appsettings*.json or data). Then sign it and create the GitHub release by hand.
#>
param(
  [Parameter(Mandatory = $true)] [string] $Version,
  [string] $Ref = "HEAD",
  [string[]] $Rid = @('linux-x64', 'linux-arm64', 'win-x64', 'win-arm64'),
  [string] $OutDir = "",
  [string] $Key = "",
  [switch] $AllowNoKey,
  [string] $Tar = "$env:SystemRoot\System32\tar.exe"
)
$ErrorActionPreference = 'Stop'
function Fail([string]$m) { Write-Host "FAILED: $m" -ForegroundColor Red; exit 1 }
function RunGit { $old = $ErrorActionPreference; $ErrorActionPreference = 'Continue'; try { $o = & git @args 2>&1 | ForEach-Object { "$_" }; return ,@($o) } finally { $ErrorActionPreference = $old } }
function Q([string]$s) { return '"' + $s + '"' }

$Rid = @($Rid | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ -ne '' } | Select-Object -Unique)
if ($Version -notmatch '^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$') { Fail "-Version must look like 0.7.1 or 0.8.0-pre.1" }
foreach ($r in $Rid) { if ($r -notin 'linux-x64', 'linux-arm64', 'win-x64', 'win-arm64') { Fail "-Rid must be linux-x64, linux-arm64, win-x64 or win-arm64 (got $r)" } }
if ($Rid.Count -eq 0) { Fail "no -Rid given" }
if (-not (Test-Path -LiteralPath $Tar)) { Fail "tar not found at $Tar" }
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$sha = (RunGit -C $repo rev-parse --short=7 "$Ref^{commit}")[0]
if ($LASTEXITCODE -ne 0 -or $sha -notmatch '^[0-9a-f]{7}$') { Fail "unknown ref $Ref" }

$bi = (RunGit -C $repo show "${sha}:Server-Infinite/Matchmaking/BuildInfo.cs") -join "`n"
if ($bi -notmatch 'SemVer\s*=\s*"([^"]+)"') { Fail "couldn't read BuildInfo.SemVer at $sha" }
if ($Matches[1] -ne $Version) { Fail "BuildInfo.SemVer at $sha is $($Matches[1]), not $Version. Bump it in Server-Infinite/Matchmaking/BuildInfo.cs and commit first." }
$keys = @(RunGit -C $repo show "${sha}:config/release/server-release-public-keys.txt" | ForEach-Object { $_.Trim() } | Where-Object { $_ -ne '' -and -not $_.StartsWith('#') -and -not $_.StartsWith('fatal') })
if ($keys.Count -eq 0 -and -not $AllowNoKey) { Fail "config/release/server-release-public-keys.txt at $sha has no key; the new build couldn't verify later releases (use -AllowNoKey only for a test package)" }
if ($keys | Where-Object { $_ -match 'PRIVATE' }) { Fail "server-release-public-keys.txt contains private key material: remove it" }

if ($OutDir -eq '') { $OutDir = Join-Path $env:USERPROFILE "exvs2-server-release\$Version" }
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$OutDir = (Resolve-Path -LiteralPath $OutDir).Path
if ($OutDir.StartsWith($repo + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { Fail "-OutDir must be outside the repository" }
foreach ($f in 'SHA256SUMS', 'SHA256SUMS.sig') { $p = Join-Path $OutDir $f; if (Test-Path -LiteralPath $p) { Remove-Item -LiteralPath $p -Force } }

$wt = Join-Path ([IO.Path]::GetTempPath()) ("exvs2-srv-rel-" + [Guid]::NewGuid().ToString('N').Substring(0, 8))
$built = @()
try {
  $null = RunGit -C $repo worktree add --detach "$wt\src" $sha
  if ($LASTEXITCODE -ne 0) { Fail "git worktree add failed" }
  # the card server source (CardEngine=CleanRoom, docs/CARD-ENGINE.md) is the pinned submodule external/exvs2-client
  $null = RunGit -C "$wt\src" submodule update --init external/exvs2-client
  if ($LASTEXITCODE -ne 0) { Fail "git submodule update failed (external/exvs2-client)" }
  foreach ($r in $Rid) {
    $isWin = $r.StartsWith('win-')
    $top = "exvs2-server-$r"
    $archive = Join-Path $OutDir ($top + $(if ($isWin) { '.zip' } else { '.tar.gz' }))
    if (Test-Path -LiteralPath $archive) { Remove-Item -LiteralPath $archive -Force }
    $stage = Join-Path $wt "stage-$r"
    $pub = Join-Path $stage $top
    Write-Host "== building $sha for $r as $Version"
    if ($isWin) {
      # the Windows server as it runs today: net9.0-windows, self-contained single-file exe (WinForms disclaimer included)
      & dotnet publish "$wt\src\Server-Infinite\Server-Infinite.csproj" -c Release -r $r -p:SelfContained=true -o $pub -nologo -v:q
    } else {
      & dotnet publish "$wt\src\Server-Infinite\Server-Infinite.csproj" -c Release -r $r -p:LinuxHost=true -p:SelfContained=true -o $pub -nologo -v:q
    }
    if ($LASTEXITCODE -ne 0) { Fail "dotnet publish failed for $r" }
    $exe = if ($isWin) { 'Server-Infinite.exe' } else { 'Server-Infinite' }
    if (-not (Test-Path -LiteralPath (Join-Path $pub $exe))) { Fail "the $r publish has no $exe program" }
    # configuration and data never ship (the updater would skip them anyway; deploy.sh keeps the host's own)
    foreach ($n in 'Configurations', 'Data', 'Logs', 'backups') { $p = Join-Path $pub $n; if (Test-Path -LiteralPath $p) { Remove-Item -LiteralPath $p -Recurse -Force } }
    Get-ChildItem -LiteralPath $pub -File | Where-Object { $_.Name -match '^appsettings.*\.json$|^ServerInfinite\.db|^tag_|^friends|^leaderboard|^custom_rooms|^lm_pair_secret|^master_server|^mms_nodeids|^identity|\.pem$|\.key$|\.pfx$|\.pdb$' } | Remove-Item -Force
    [IO.File]::WriteAllText((Join-Path $pub 'BUILD_COMMIT'), "$sha`n", (New-Object Text.UTF8Encoding $false))
    [IO.File]::WriteAllText((Join-Path $pub 'BUILD_VERSION'), "$Version`n", (New-Object Text.UTF8Encoding $false))
    $old = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    try {
      if ($isWin) { & $Tar -a -C $stage -cf $archive $top 2>&1 | ForEach-Object { "$_" } }   # bsdtar: zip with forward-slash entries
      else { & $Tar -C $stage -czf $archive $top 2>&1 | ForEach-Object { "$_" } }
    } finally { $ErrorActionPreference = $old }
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $archive)) { Fail "packing $r failed" }
    $mb = [math]::Round((Get-Item -LiteralPath $archive).Length / 1MB, 1)
    Write-Host "Built $archive ($mb MB, commit $sha, version $Version)" -ForegroundColor Green
    $built += $archive
    Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
  }
} finally {
  $null = RunGit -C $repo worktree remove --force "$wt\src"
  Remove-Item -LiteralPath $wt -Recurse -Force -ErrorAction SilentlyContinue
}

if ($Key -ne '') {
  & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'sign-server-release.ps1') -Archive $built -Key $Key
  if ($LASTEXITCODE -ne 0) { Fail "signing failed" }
} else {
  Write-Host "Next: sign all of them in one go (the key stays on this PC):"
  Write-Host ("  powershell -ExecutionPolicy Bypass -File tools\release\sign-server-release.ps1 -Archive " + (($built | ForEach-Object { Q $_ }) -join ','))
}
$pre = if ($Version -match '-') { ' --prerelease' } else { '' }
$assets = (($built + (Join-Path $OutDir 'SHA256SUMS') + (Join-Path $OutDir 'SHA256SUMS.sig')) | ForEach-Object { Q $_ }) -join ' '
Write-Host "Then publish (run it yourself):"
Write-Host ("  gh release create v$Version --repo ServerOmega/exvs2-server --target $sha --title " + (Q "Matchmaker $Version") + $pre + " " + $assets)
