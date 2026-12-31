<#
.SYNOPSIS
  Waits until GitHub has built a pushed commit, and shows the result. Ends with code 1 when something failed.
.EXAMPLE
  git push origin my-branch; tools/wait-for-build.ps1
#>
param([string] $Commit = (git rev-parse HEAD))
$ErrorActionPreference = 'Stop'

# It takes some seconds before GitHub knows the run of a push.
for ($i = 0; -not $run -and $i -lt 20; $i++) {
    if ($i) { Start-Sleep -Seconds 5 }
    $run = gh run list --workflow Build --commit $Commit --limit 1 --json databaseId --jq '.[0].databaseId'
}
if (-not $run) { throw "GitHub has no build of $Commit. Only the last commit of a push is built." }

gh run watch $run --interval 15 --exit-status > $null
$code = $LASTEXITCODE
gh run view $run
exit $code