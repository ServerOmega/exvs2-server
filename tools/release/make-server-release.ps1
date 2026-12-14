<#
  make-server-release.ps1 - builds an EXVS2 server (matchmaker) release package for the opt-in auto-updater.
  Runs on the Windows PC (the .NET 9 SDK cross-publishes linux-x64). No admin needed. Never uploads anything.

    powershell -ExecutionPolicy Bypass -File tools\release\make-server-release.ps1 -Version 0.7.1
    ... -Version 0.7.1 -Key "<path to the private .pem>"     also signs (sign-server-release.ps1)
    ... -Ref <commit>                                          build another committed ref (default HEAD)

  Like tools/vps/deploy.sh it builds a COMMITTED ref in a throwaway git worktree, so uncommitted edits never ship.
  It refuses when -Version isn't the SemVer in Server-Infinite/Matchmaking/BuildInfo.cs at that ref (bump it and commit
  first: servers compare that number and never install the same or an older version), or when
  config/release/server-release-public-keys.txt has no key (the new build couldn't verify the release after it).
  Output: <OutDir>\exvs2-server-linux-x64.tar.gz holding exvs2-server-linux-x64/ (program files, BUILD_COMMIT,
  BUILD_VERSION; never Configurations/, appsettings*.json or data). Then sign it and create the GitHub release by hand.
#>
param(
  [Parameter(Mandatory = $true)] [string] $Version,
  [string] $Ref = "HEAD",
  [string] $Rid = "linux-x64",
  [string] $OutDir = "",
  [string] $Key = "",
  [switch] $AllowNoKey,
  [string] $Tar = "$env:SystemRoot\System32\tar.exe"
)
$ErrorActionPreference = 'Stop'
function Fail([string]$m) { Write-Host "FAILED: $m" -ForegroundColor Red; exit 1 }
function RunGit { $old = $ErrorActionPreference; $ErrorActionPreference = 'Continue'; try { $o = & git @args 2>&1 | ForEach-Object { "$_" }; return ,@($o) } finally { $ErrorActionPreference = $old } }

if ($Version -notmatch '^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$') { Fail "-Version must look like 0.7.1 or 0.8.0-pre.1" }
if ($Rid -notin 'linux-x64', 'linux-arm64') { Fail "-Rid must be linux-x64 or linux-arm64" }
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
$top = "exvs2-server-$Rid"
$archive = Join-Path $OutDir "$top.tar.gz"
foreach ($f in $archive, (Join-Path $OutDir 'SHA256SUMS'), (Join-Path $OutDir 'SHA256SUMS.sig')) { if (Test-Path -LiteralPath $f) { Remove-Item -LiteralPath $f -Force } }

$wt = Join-Path ([IO.Path]::GetTempPath()) ("exvs2-srv-rel-" + [Guid]::NewGuid().ToString('N').Substring(0, 8))
$stage = Join-Path $wt 'stage'
$pub = Join-Path $stage $top
try {
  $null = RunGit -C $repo worktree add --detach "$wt\src" $sha
  if ($LASTEXITCODE -ne 0) { Fail "git worktree add failed" }
  Write-Host "== building $sha for $Rid as $Version"
  & dotnet publish "$wt\src\Server-Infinite\Server-Infinite.csproj" -c Release -r $Rid -p:LinuxHost=true -p:SelfContained=true -o $pub -nologo -v:q
  if ($LASTEXITCODE -ne 0) { Fail "dotnet publish failed" }
  if (-not (Test-Path -LiteralPath (Join-Path $pub 'Server-Infinite'))) { Fail "the publish has no Server-Infinite program" }
  # configuration and data never ship (the updater would skip them anyway; deploy.sh keeps the host's own)
  foreach ($n in 'Configurations', 'Data', 'Logs', 'backups') { $p = Join-Path $pub $n; if (Test-Path -LiteralPath $p) { Remove-Item -LiteralPath $p -Recurse -Force } }
  Get-ChildItem -LiteralPath $pub -File | Where-Object { $_.Name -match '^appsettings.*\.json$|^ServerInfinite\.db|^tag_|^friends|^leaderboard|^custom_rooms|^lm_pair_secret|^master_server|^mms_nodeids|^identity|\.pem$|\.key$|\.pfx$|\.pdb$' } | Remove-Item -Force
  [IO.File]::WriteAllText((Join-Path $pub 'BUILD_COMMIT'), "$sha`n", (New-Object Text.UTF8Encoding $false))
  [IO.File]::WriteAllText((Join-Path $pub 'BUILD_VERSION'), "$Version`n", (New-Object Text.UTF8Encoding $false))
  $old = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
  try { & $Tar -C $stage -czf $archive $top 2>&1 | ForEach-Object { "$_" } } finally { $ErrorActionPreference = $old }
  if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $archive)) { Fail "tar failed" }
} finally {
  $null = RunGit -C $repo worktree remove --force "$wt\src"
  Remove-Item -LiteralPath $wt -Recurse -Force -ErrorAction SilentlyContinue
}
$mb = [math]::Round((Get-Item -LiteralPath $archive).Length / 1MB, 1)
Write-Host "Built $archive ($mb MB, commit $sha, version $Version)" -ForegroundColor Green

if ($Key -ne '') {
  & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'sign-server-release.ps1') -Archive $archive -Key $Key
  if ($LASTEXITCODE -ne 0) { Fail "signing failed" }
} else {
  Write-Host "Next: sign it (the key stays on this PC):"
  Write-Host "  powershell -ExecutionPolicy Bypass -File tools\release\sign-server-release.ps1 -Archive `"$archive`""
}
$pre = if ($Version -match '-') { ' --prerelease' } else { '' }
Write-Host "Then publish (run it yourself):"
Write-Host "  gh release create v$Version --repo ServerOmega/exvs2-server --target $sha --title `"Matchmaker $Version`"$pre `"$archive`" `"$OutDir\SHA256SUMS`" `"$OutDir\SHA256SUMS.sig`""
