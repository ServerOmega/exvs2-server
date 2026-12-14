<#
  sign-server-release.ps1 - signs an EXVS2 server (matchmaker) release (Linux tar.gz for the opt-in auto-updater, plus the Windows zips). No admin needed.
  Same signature scheme and checks as the Client's sign-release.ps1 (docs/AUTO-UPDATE.md).

  Pass every archive in one go (comma separated): one SHA256SUMS lists them all and one signature covers it.
  Writes, next to the archive(s):
    SHA256SUMS      one line per archive: "<sha256 hex>  <file name>" (LF line endings)
    SHA256SUMS.sig  one line: "exvs2-sig-v1 " + base64(ECDSA P-256 / SHA-256 signature, raw r||s, 64 bytes)
  Upload the archive(s), SHA256SUMS and SHA256SUMS.sig to the GitHub release of ServerOmega/exvs2-server. A server
  refuses a release without all three, or whose signature doesn't match a key in config/release/server-release-public-keys.txt
  as built into the server it runs.

  Usage:
    powershell -ExecutionPolicy Bypass -File tools\release\sign-server-release.ps1 -Archive "C:\exvs2-server-release\0.7.1\exvs2-server-linux-x64.tar.gz"
    ... -Key "<path to the private .pem>"   (default: exvs2-release-key-1.pem in your exvs2-release-keys folder)

  The private key is only passed to openssl to sign and to derive its public half. It is never printed, copied or
  written anywhere else. The derived public key must be listed in config/release/server-release-public-keys.txt, and
  the signature is checked with openssl against that public key before the script reports success.
#>
param(
  [Parameter(Mandatory = $true)] [string[]] $Archive,
  [string] $Key = "$env:USERPROFILE\exvs2-release-keys\exvs2-release-key-1.pem",
  [string] $PublicKeyFile = "",
  [string] $RepoKeysFile = "",
  [string] $OpenSsl = "C:\Program Files\Git\usr\bin\openssl.exe",
  [string] $Tar = "$env:SystemRoot\System32\tar.exe"
)
$ErrorActionPreference = 'Stop'

function Fail([string]$m) { Write-Host "FAILED: $m" -ForegroundColor Red; exit 1 }
function Ossl {
  $old = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
  try { $out = & $OpenSsl @args 2>&1 | ForEach-Object { "$_" }; return ,@($out) } finally { $ErrorActionPreference = $old }
}

if ($RepoKeysFile -eq '') { $RepoKeysFile = Join-Path $PSScriptRoot '..\..\config\release\server-release-public-keys.txt' }
if (-not (Test-Path -LiteralPath $OpenSsl)) { Fail "openssl not found at $OpenSsl (Git for Windows)" }
if (-not (Test-Path -LiteralPath $Tar)) { Fail "tar not found at $Tar" }
if (-not (Test-Path -LiteralPath $Key)) { Fail "private key not found: $Key" }
if ($PublicKeyFile -eq '') { $PublicKeyFile = [IO.Path]::ChangeExtension($Key, '.pub.txt') }
if (-not (Test-Path -LiteralPath $PublicKeyFile)) { Fail "public key file not found: $PublicKeyFile" }
if (-not (Test-Path -LiteralPath $RepoKeysFile)) { Fail "server key list not found: $RepoKeysFile" }
$repoKeys = @(Get-Content -LiteralPath $RepoKeysFile | ForEach-Object { $_.Trim() } | Where-Object { $_ -ne '' -and -not $_.StartsWith('#') })
if ($repoKeys.Count -eq 0) { Fail "config/release/server-release-public-keys.txt has no key yet: add the public half of the key that signs server releases, commit it, build, then sign" }

# ---- archives: exvs2-server-linux-x64.tar.gz / linux-arm64, one top folder holding Server-Infinite + BUILD_VERSION ----
$names = @{}
$dir = $null
$Archive = @($Archive | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ -ne '' })
foreach ($a in $Archive) {
  if (-not (Test-Path -LiteralPath $a)) { Fail "archive not found: $a" }
  $full = (Resolve-Path -LiteralPath $a).Path
  $n = [IO.Path]::GetFileName($full)
  if ($n -notmatch '^exvs2-server-(linux-x64|linux-arm64)\.tar\.gz$|^exvs2-server-(win-x64|win-arm64)\.zip$') { Fail "$n is not a server release asset name. Use exvs2-server-<linux-x64|linux-arm64>.tar.gz or exvs2-server-<win-x64|win-arm64>.zip" }
  $isWin = $n.EndsWith('.zip')
  $top = $n.Substring(0, $n.Length - $(if ($isWin) { '.zip'.Length } else { '.tar.gz'.Length }))
  $d = [IO.Path]::GetDirectoryName($full)
  if ($dir -eq $null) { $dir = $d } elseif ($d -ne $dir) { Fail "put every archive in the same folder (SHA256SUMS goes next to them)" }
  if ($names.ContainsKey($n)) { Fail "$n given twice" }
  $old = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
  try { $list = @(& $Tar $(if ($isWin) { '-tf' } else { '-tzf' }) $full 2>$null | ForEach-Object { "$_" } | Where-Object { -not $_.EndsWith('/') }) } finally { $ErrorActionPreference = $old }
  if ($LASTEXITCODE -ne 0 -or $list.Count -eq 0) { Fail "$n is not a readable archive" }
  $e = @($list | ForEach-Object { $_.Replace('\','/') -replace '^\./','' } | Where-Object { $_ -ne '' })
  $tops = @($e | ForEach-Object { $_.Split('/')[0] } | Sort-Object -Unique)
  if ($tops.Count -ne 1 -or $tops[0] -ne $top) { Fail "$n must have exactly one top folder named $top (found: $($tops -join ', '))" }
  foreach ($must in $(if ($isWin) { 'Server-Infinite.exe' } else { 'Server-Infinite' }), 'BUILD_VERSION', 'BUILD_COMMIT') {
    if (-not ($e -contains "$top/$must")) { Fail "$n has no $top/$must (build it with make-server-release.ps1)" }
  }
  $bad = @($e | Where-Object { $p = $_.Split('/'); $p.Length -ge 2 -and ($p[1] -match '^(Configurations|Data|Logs|backups)$' -or $p[1] -match '^appsettings.*\.json$|^ServerInfinite\.db|^tag_|^friends|^leaderboard|^custom_rooms|^lm_pair_secret|^master_server|^mms_nodeids|^identity') -or $_ -match '\.pem$|\.key$|\.pfx$|\.db$' })
  if ($bad.Count -gt 0) { Fail ("$n contains configuration, data or key files that must never ship: " + ($bad -join ', ')) }
  $names[$n] = $full
}
$keyFull = (Resolve-Path -LiteralPath $Key).Path
if ($keyFull.StartsWith($dir + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { Fail "the private key is inside the release folder. Keep it in exvs2-release-keys." }
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
if ($keyFull.StartsWith($repoRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { Fail "the private key is inside the repository. Keep it in exvs2-release-keys." }

$tmp = Join-Path ([IO.Path]::GetTempPath()) ("exvs2-sign-" + [Guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Path $tmp | Out-Null
try {
  $derivedDer = Join-Path $tmp 'derived.pub.der'
  $null = Ossl pkey -in $keyFull -pubout -outform DER -out $derivedDer
  if ($LASTEXITCODE -ne 0 -or -not (Test-Path $derivedDer)) { Fail "openssl could not read the private key" }
  $derived = [Convert]::ToBase64String([IO.File]::ReadAllBytes($derivedDer))
  $pubTxt = ([IO.File]::ReadAllText($PublicKeyFile)).Trim()
  if ($derived -ne $pubTxt) { Fail "the private key does not match $PublicKeyFile" }
  if (-not $derived.StartsWith('MFkw')) { Fail "the key is not an ECDSA P-256 key" }
  if (-not ($repoKeys -contains $derived)) { Fail "this key ($($derived.Substring(0,16))...) is not in config/release/server-release-public-keys.txt, so servers would reject the release" }

  $lines = foreach ($n in ($names.Keys | Sort-Object)) {
    (Get-FileHash -LiteralPath $names[$n] -Algorithm SHA256).Hash.ToLowerInvariant() + '  ' + $n
  }
  $sumsText = ($lines -join "`n") + "`n"
  $sumsPath = Join-Path $dir 'SHA256SUMS'
  $sigPath = Join-Path $dir 'SHA256SUMS.sig'
  [IO.File]::WriteAllBytes($sumsPath, [Text.Encoding]::ASCII.GetBytes($sumsText))

  $sigDer = Join-Path $tmp 'sig.der'
  $null = Ossl dgst -sha256 -sign $keyFull -out $sigDer $sumsPath
  if ($LASTEXITCODE -ne 0 -or -not (Test-Path $sigDer)) { Fail "openssl could not sign SHA256SUMS" }
  $der = [IO.File]::ReadAllBytes($sigDer)
  function ReadInt([byte[]]$b, [ref]$i) {
    if ($b[$i.Value] -ne 0x02) { throw "bad DER integer" }
    $len = $b[$i.Value + 1]; $start = $i.Value + 2
    $v = $b[$start..($start + $len - 1)]
    $i.Value = $start + $len
    while ($v.Length -gt 32 -and $v[0] -eq 0) { $v = $v[1..($v.Length - 1)] }
    if ($v.Length -gt 32) { throw "integer too long" }
    $out = New-Object byte[] 32
    [Array]::Copy([byte[]]$v, 0, $out, 32 - $v.Length, $v.Length)
    return $out
  }
  if ($der[0] -ne 0x30) { Fail "unexpected signature format from openssl" }
  $pos = 2; if ($der[1] -band 0x80) { $pos = 2 + ($der[1] -band 0x7f) }
  $r = ReadInt $der ([ref]$pos); $s = ReadInt $der ([ref]$pos)
  $raw = New-Object byte[] 64
  [Array]::Copy($r, 0, $raw, 0, 32); [Array]::Copy($s, 0, $raw, 32, 32)
  [IO.File]::WriteAllBytes($sigPath, [Text.Encoding]::ASCII.GetBytes("exvs2-sig-v1 " + [Convert]::ToBase64String($raw) + "`n"))

  # ---- verify what was written with the PUBLIC key only ----
  $line = ([IO.File]::ReadAllText($sigPath)).Trim()
  $back = [Convert]::FromBase64String($line.Substring(13))
  if ($back.Length -ne 64) { Fail "signature is not 64 bytes" }
  function DerInt([byte[]]$x) {
    $i = 0; while ($i -lt 31 -and $x[$i] -eq 0) { $i++ }
    $v = [byte[]]$x[$i..31]
    if ($v[0] -band 0x80) { $v = [byte[]](@([byte]0) + $v) }
    return [byte[]](@([byte]2, [byte]$v.Length) + $v)
  }
  $body = [byte[]]((DerInt ([byte[]]$back[0..31])) + (DerInt ([byte[]]$back[32..63])))
  $der2 = [byte[]](@([byte]0x30, [byte]$body.Length) + $body)
  $sigDer2 = Join-Path $tmp 'check.der'; [IO.File]::WriteAllBytes($sigDer2, $der2)
  $pubPem = Join-Path $tmp 'pub.pem'
  $wrapped = ($pubTxt -split '(.{64})' | Where-Object { $_ }) -join "`n"
  [IO.File]::WriteAllText($pubPem, "-----BEGIN PUBLIC KEY-----`n$wrapped`n-----END PUBLIC KEY-----`n")
  $res = Ossl dgst -sha256 -verify $pubPem -signature $sigDer2 $sumsPath
  if ($LASTEXITCODE -ne 0 -or (($res -join ' ') -notmatch 'Verified OK')) {
    Remove-Item -LiteralPath $sigPath -Force
    Fail "the signature did not verify against $PublicKeyFile (SHA256SUMS.sig removed)"
  }
  foreach ($n in $names.Keys) {
    $h = (Get-FileHash -LiteralPath $names[$n] -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($sumsText -notmatch [regex]::Escape("$h  $n")) { Fail "$n changed while signing" }
  }
} finally {
  Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host "Signed and verified (public key $($pubTxt.Substring(0,16))...)." -ForegroundColor Green
Write-Host "Upload these to the GitHub release of ServerOmega/exvs2-server (tag v<version>):"
foreach ($n in ($names.Keys | Sort-Object)) { Write-Host "  $($names[$n])" }
Write-Host "  $sumsPath"
Write-Host "  $sigPath"
Get-Content -LiteralPath $sumsPath
