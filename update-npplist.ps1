#Requires -Version 7.0
<#
.SYNOPSIS
  Opens a PR to notepad-plus-plus/nppPluginList updating the NavigateTo entry
  from the newest GitHub release of this repo that has x64+x86 zips.

.DESCRIPTION
  Dry-run by default: resolves the release, hashes the zips, reads the
  NavigateTo.dll FileVersion, applies the JSON edits in a throwaway clone, and
  prints the diff, PR body and the commands a real run would execute.
  The release resolver skips GitHub pre-releases by default; pass
  -IncludePrerelease to consider them as candidates too.
  -Submit forks the list repo if needed, pushes branch npplist-<tag> and opens
  the PR. Upstream CI (validator.py) checks that the JSON version equals the
  DLL FileVersion and that id is the SHA-256 of the release zip.

.EXAMPLE
  .\update-npplist.ps1
  .\update-npplist.ps1 -Submit
#>
[CmdletBinding()]
param(
  [switch]$Submit,
  [switch]$IncludePrerelease,
  [string]$RepoOverride,
  [string]$ForkOwner
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$ProgressPreference = 'SilentlyContinue'

$UpstreamRepo = 'notepad-plus-plus/nppPluginList'
$Plugin = 'NavigateTo'
$JsonPaths = @('src/pl.x64.json', 'src/pl.x86.json')
$NL = [Environment]::NewLine

function Invoke-Native {
  [CmdletBinding()]
  param(
    [Parameter(Mandatory, Position = 0)][string]$FilePath,
    [Parameter(Position = 1)][string[]]$Arguments = @(),
    [switch]$Capture,
    [switch]$AllowNonZero,
    [switch]$Quiet
  )
  if (-not $Quiet) { Write-Host "> $FilePath $($Arguments -join ' ')" -ForegroundColor DarkGray }
  $out = $null
  if ($Capture) { $out = & $FilePath @Arguments }
  else { & $FilePath @Arguments | ForEach-Object { Write-Host $_ } }
  $code = $LASTEXITCODE
  if ($code -ne 0 -and -not $AllowNonZero) {
    throw "Command failed (exit $code): $FilePath $($Arguments -join ' ')"
  }
  [pscustomobject]@{ ExitCode = $code; Out = $out }
}

function Resolve-LatestRelease([string]$Repo, [switch]$IncludePrerelease) {
  $listOut = (Invoke-Native gh @('release', 'list', '-R', $Repo, '--limit', '100',
    '--json', 'tagName,isDraft,isPrerelease,createdAt') -Capture -Quiet).Out
  $candidates = $listOut | ConvertFrom-Json |
    Where-Object { -not $_.isDraft } |
    Where-Object { $IncludePrerelease -or -not $_.isPrerelease } |
    Sort-Object { [datetime]$_.createdAt } -Descending
  if (-not $candidates) {
    throw $(if ($IncludePrerelease) {
      "No releases found in $Repo"
    } else {
      "No non-prerelease releases found in $Repo; re-run with -IncludePrerelease to consider pre-releases."
    })
  }

  $examined = [System.Collections.Generic.List[object]]::new()
  foreach ($c in $candidates) {
    $view = (Invoke-Native gh @('release', 'view', $c.tagName, '-R', $Repo,
      '--json', 'tagName,url,isPrerelease,assets') -Capture -Quiet).Out | ConvertFrom-Json
    if (-not $IncludePrerelease -and $view.isPrerelease) {
      $examined.Add([pscustomobject]@{ Tag = $view.tagName + ' (pre-release)'; Assets = @($view.assets.name) })
      continue
    }
    $zips = @($view.assets | Where-Object { $_.state -eq 'uploaded' -and $_.name -imatch ('^' + [regex]::Escape($Plugin) + '.*\.zip$') })
    $x64 = @($zips | Where-Object { $_.name -imatch '_x64\.zip$' })
    $x86 = @($zips | Where-Object { $_.name -imatch '_x86\.zip$' })
    if ($zips.Count -eq 2 -and $x64.Count -eq 1 -and $x86.Count -eq 1) {
      return [pscustomobject]@{ Release = $view; X64 = $x64[0]; X86 = $x86[0] }
    }
    $examined.Add([pscustomobject]@{ Tag = $view.tagName; Assets = @($view.assets.name) })
  }
  $report = ($examined | ForEach-Object { '  ' + $_.Tag + ': ' + ($_.Assets -join ', ') }) -join $NL
  $preNote = if ($IncludePrerelease) { '' } else { ' Pre-releases were excluded by default; re-run with -IncludePrerelease to consider them.' }
  throw ('No release with exactly one x64 and one x86 ' + $Plugin + ' zip found in ' + $Repo + '.' + $preNote + $NL + 'Examined (newest first):' + $NL + $report)
}

function Get-ZipInfo($Release, $Asset, [string]$Arch, [string]$Repo, [string]$WorkDir) {
  $dir = Join-Path $WorkDir ('dl-' + $Arch)
  New-Item -ItemType Directory -Path $dir | Out-Null
  Invoke-Native gh @('release', 'download', $Release.tagName, '-R', $Repo, '-p', $Asset.name, '-D', $dir) | Out-Null
  $zip = Join-Path $dir $Asset.name
  $sha = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
  if ('digest' -in $Asset.PSObject.Properties.Name -and $Asset.digest -and $Asset.digest -ne ('sha256:' + $sha)) {
    throw ('SHA-256 mismatch for ' + $Asset.name + ': computed ' + $sha + ', GitHub reports ' + $Asset.digest)
  }
  $extractDir = Join-Path $WorkDir ('dll-' + $Arch)
  Expand-Archive -LiteralPath $zip -DestinationPath $extractDir
  $dll = Join-Path $extractDir ($Plugin + '.dll')
  if (-not (Test-Path -LiteralPath $dll)) {
    throw ($Plugin + '.dll not found at the zip root of ' + $Asset.name + ' (validator.py requires it there)')
  }
  $fv = (Get-Item -LiteralPath $dll).VersionInfo.FileVersion
  [pscustomobject]@{
    Zip         = $Asset.name
    ZipUrl      = $Asset.url
    Sha256      = $sha
    FileVersion = $fv
  }
}

function Update-JsonEntry([string]$Path, [string]$Version, [string]$Id, [string]$Repository) {
  $raw = [IO.File]::ReadAllText($Path)
  $bytes = [IO.File]::ReadAllBytes($Path)
  $hasBom = ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF)
  $nl = if ($raw -match '\r\n') { "`r`n" } else { "`n" }
  $lines = $raw -split '\r?\n'

  $folderPattern = '"folder-name"\s*:\s*"' + [regex]::Escape($Plugin) + '"'
  $nameLine = -1
  for ($i = 0; $i -lt $lines.Count; $i++) {
    if ($lines[$i] -match $folderPattern) { $nameLine = $i; break }
  }
  if ($nameLine -lt 0) { throw "No $Plugin entry found in $Path" }

  $start = -1
  for ($i = $nameLine; $i -ge 0; $i--) {
    if ($lines[$i].Trim() -match '^\{$') { $start = $i; break }
  }
  $end = -1
  for ($i = $nameLine; $i -lt $lines.Count; $i++) {
    if ($lines[$i].Trim() -match '^\},?$') { $end = $i; break }
  }
  if ($start -lt 0 -or $end -lt 0) { throw "Cannot determine entry block bounds for $Plugin in $Path" }

  $values = [ordered]@{ version = $Version; id = $Id; repository = $Repository }
  $found = @{}
  for ($i = $start; $i -le $end; $i++) {
    foreach ($key in $values.Keys) {
      $pattern = '^(\s*"' + $key + '"\s*:\s*)"[^"]*("\s*,?\s*)$'
      if ($lines[$i] -match $pattern) {
        if ($found.ContainsKey($key)) { throw ('Duplicate "' + $key + '" key in ' + $Plugin + ' entry of ' + $Path) }
        $lines[$i] = $Matches[1] + '"' + $values[$key] + $Matches[2]
        $found[$key] = $true
      }
    }
  }
  foreach ($key in $values.Keys) {
    if (-not $found.ContainsKey($key)) { throw ('Key "' + $key + '" not found in ' + $Plugin + ' entry of ' + $Path) }
  }

  [IO.File]::WriteAllText($Path, ($lines -join $nl), [Text.UTF8Encoding]::new($hasBom))
  try { Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json | Out-Null }
  catch { throw "Modified $Path no longer parses as JSON: $_" }
}

$work = $null
try {
  $repo = if ($RepoOverride) { $RepoOverride } else {
    (Invoke-Native gh @('repo', 'view', '--json', 'nameWithOwner', '--jq', '.nameWithOwner') -Capture -Quiet).Out.Trim()
  }
  $fork = if ($ForkOwner) { $ForkOwner } else {
    (Invoke-Native gh @('api', 'user', '--jq', '.login') -Capture -Quiet).Out.Trim()
  }

  $baseDir = Join-Path $env:TEMP 'opencode\npplist'
  $work = Join-Path $baseDir ((Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [guid]::NewGuid().ToString('N').Substring(0, 6))
  New-Item -ItemType Directory -Path $work -Force | Out-Null

  Write-Host "== Resolving latest release of $repo with x64+x86 $Plugin zips ==" -ForegroundColor Cyan
  $chosen = Resolve-LatestRelease $repo -IncludePrerelease:$IncludePrerelease
  $release = $chosen.Release
  $preTag = if ($release.isPrerelease) { 'prerelease=True' } else { 'prerelease=False' }
  $preMode = if ($IncludePrerelease) { 'pre-releases included' } else { 'pre-releases excluded by default' }
  Write-Host ('Chosen release: {0}  {1}  {2}  [{3}]' -f $release.tagName, $preTag, $release.url, $preMode)

  Write-Host ''
  Write-Host '== Downloading, hashing, reading DLL versions ==' -ForegroundColor Cyan
  $info64 = Get-ZipInfo $release $chosen.X64 'x64' $repo $work
  $info86 = Get-ZipInfo $release $chosen.X86 'x86' $repo $work
  if ($info64.FileVersion -ne $info86.FileVersion) {
    throw ('FileVersion differs between architectures: x64=' + $info64.FileVersion + ' x86=' + $info86.FileVersion)
  }
  $fileVersion = $info64.FileVersion
  if ($fileVersion -notmatch '^\d+\.\d+\.\d+\.\d+$') {
    throw "FileVersion '$fileVersion' is not 4-part numeric"
  }
  foreach ($p in @(@{ A = 'x64'; I = $info64 }, @{ A = 'x86'; I = $info86 })) {
    Write-Host ('{0}: {1}  sha256={2}  FileVersion={3}' -f $p.A, $p.I.Zip, $p.I.Sha256, $p.I.FileVersion)
    Write-Host ('     url: {0}' -f $p.I.ZipUrl)
  }

  $branch = 'npplist-' + (($release.tagName -replace '[\\/:?*\[\]\s]', '-') -replace '[./]+$', '')

  Write-Host ''
  Write-Host "== Preparing branch $branch against $UpstreamRepo ==" -ForegroundColor Cyan
  $forkRepo = "${fork}/nppPluginList"
  $forkExists = (Invoke-Native gh @('repo', 'view', $forkRepo, '--json', 'nameWithOwner') -Capture -AllowNonZero -Quiet).ExitCode -eq 0
  if (-not $forkExists) {
    if ($Submit) {
      Invoke-Native gh @('repo', 'fork', $UpstreamRepo, '--clone=false')
    } else {
      Write-Host "[dry-run] fork $forkRepo does not exist; real run would create it via 'gh repo fork'. Cloning upstream directly."
    }
  }
  $cloneSource = if ($forkExists) { "https://github.com/${forkRepo}.git" } else { "https://github.com/${UpstreamRepo}.git" }
  $defaultBranch = (Invoke-Native gh @('repo', 'view', $UpstreamRepo, '--json', 'defaultBranchRef', '--jq', '.defaultBranchRef.name') -Capture -Quiet).Out.Trim()

  $clone = Join-Path $work 'nppPluginList'
  Invoke-Native git @('clone', '--quiet', $cloneSource, $clone) | Out-Null
  Invoke-Native git @('-C', $clone, 'remote', 'add', 'upstream', "https://github.com/${UpstreamRepo}.git") | Out-Null
  Invoke-Native git @('-C', $clone, 'fetch', '--quiet', 'upstream', "refs/heads/${defaultBranch}:refs/remotes/upstream/${defaultBranch}") | Out-Null
  Invoke-Native git @('-C', $clone, 'checkout', '-q', '-B', $branch, "upstream/${defaultBranch}") | Out-Null

  $openPrs = (Invoke-Native gh @('pr', 'list', '--repo', $UpstreamRepo, '--state', 'open',
    '--json', 'url,headRefName,headRepositoryOwner') -Capture -Quiet).Out | ConvertFrom-Json
  $existingPr = @($openPrs | Where-Object { $_.headRefName -eq $branch -and $_.headRepositoryOwner.login -eq $fork })
  if ($existingPr.Count -gt 0) {
    Write-Host ("Open PR already exists for ${fork}:${branch}: " + $existingPr[0].url)
    if ($Submit) { exit 0 }
    Write-Host '[dry-run] real run would exit here without pushing; continuing to show the diff.'
  }

  Write-Host ''
  Write-Host "== Updating $Plugin entry in $($JsonPaths -join ', ') ==" -ForegroundColor Cyan
  Update-JsonEntry (Join-Path $clone $JsonPaths[0]) $fileVersion $info64.Sha256 $info64.ZipUrl
  Update-JsonEntry (Join-Path $clone $JsonPaths[1]) $fileVersion $info86.Sha256 $info86.ZipUrl

  $diffRaw = (((Invoke-Native git @('-C', $clone, 'diff', '--unified=0') -Capture -Quiet).Out) -join [char]10)
  if (-not $diffRaw.Trim()) {
    Write-Host 'JSON entries already carry this version/hash/URL - nothing to do, no PR needed.'
    exit 0
  }
  $diffFiles = @([regex]::Matches($diffRaw, '(?m)^diff --git a/(\S+) b/(\S+)$') | ForEach-Object { $_.Groups[2].Value } | Sort-Object -Unique)
  foreach ($f in $diffFiles) {
    if ($f -notin $JsonPaths) { throw "Unexpected file in diff: $f" }
  }
  $badLines = @()
  foreach ($line in ($diffRaw -split '\r?\n')) {
    $isContent = ($line.StartsWith('+') -or $line.StartsWith('-')) -and -not $line.StartsWith('+++') -and -not $line.StartsWith('---')
    if ($isContent -and $line -notmatch '^[+-]\s*"(version|id|repository)"\s*:') { $badLines += $line }
  }
  if ($badLines.Count -gt 0) {
    throw ('Diff touches lines beyond version/id/repository of the ' + $Plugin + ' entry:' + $NL + ($badLines -join $NL))
  }
  Write-Host ('Diff is confined to version/id/repository lines in: ' + ($diffFiles -join ', '))

  $title = "$Plugin $fileVersion"
  $body = @(
    ('Update {0} to {1} (release {2}).' -f $Plugin, $fileVersion, $release.tagName),
    '',
    '| arch | zip | SHA-256 | release URL |',
    '| ---- | --- | ------- | ----------- |',
    ('| x64 | {0} | {1} | {2} |' -f $info64.Zip, $info64.Sha256, $info64.ZipUrl),
    ('| x86 | {0} | {1} | {2} |' -f $info86.Zip, $info86.Sha256, $info86.ZipUrl),
    '',
    ('Release page: {0}' -f $release.url),
    ('{0}.dll is at the zip root of both archives; version, id (zip SHA-256) and repository (direct zip URL) updated in both src/pl.x64.json and src/pl.x86.json.' -f $Plugin)
  ) -join $NL

  Write-Host ''
  Write-Host '== git diff ==' -ForegroundColor Cyan
  Invoke-Native git @('-C', $clone, 'diff') | Out-Null

  Write-Host ''
  Write-Host '== PR ==' -ForegroundColor Cyan
  Write-Host "Title: $title"
  Write-Host 'Body:'
  Write-Host $body

  if ($Submit) {
    Write-Host ''
    Write-Host '== Submitting ==' -ForegroundColor Cyan
    $addArgs = @('-C', $clone, 'add', '--') + $JsonPaths
    Invoke-Native git $addArgs | Out-Null
    Invoke-Native git @('-C', $clone, 'commit', '-m', ('update {0} to {1}' -f $Plugin, $fileVersion))
    Invoke-Native git @('-C', $clone, 'push', '--force-with-lease', '-u', 'origin', $branch)
    $prUrl = (Invoke-Native gh @('pr', 'create', '--repo', $UpstreamRepo, '--head', "${fork}:$branch",
      '--title', $title, '--body', $body) -Capture).Out.Trim()
    Write-Host "PR created: $prUrl"
  } else {
    Write-Host ''
    Write-Host '== [dry-run] commands a -Submit run would execute ==' -ForegroundColor Cyan
    Write-Host ('git -C <temp-clone> add -- ' + ($JsonPaths -join ' '))
    Write-Host ('git -C <temp-clone> commit -m "update {0} to {1}"' -f $Plugin, $fileVersion)
    Write-Host ('git -C <temp-clone> push --force-with-lease -u origin ' + $branch)
    Write-Host ('gh pr create --repo ' + $UpstreamRepo + ' --head ' + "${fork}:$branch" + ' --title "' + $title + '" --body <body above>')
    if (-not $forkExists) { Write-Host ('gh repo fork ' + $UpstreamRepo + ' --clone=false   (before the clone step)') }
  }
}
finally {
  if ($work -and (Test-Path -LiteralPath $work)) {
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
    Write-Host ('' + $NL + 'Cleaned up temp dir ' + $work)
  }
}
