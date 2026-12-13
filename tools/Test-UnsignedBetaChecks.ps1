#requires -Version 7.0
param([Parameter(Mandatory)][string]$Repository, [Parameter(Mandatory)][string]$Commit)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
try {
    if ($env:GITHUB_EVENT_NAME -cne 'workflow_dispatch' -or $env:GITHUB_REF -cne 'refs/heads/main' -or $env:GITHUB_REPOSITORY -cne 'Mina1399-web/PC-Agent') { throw 'beta_gate_context_invalid' }
    if ($Commit -cnotmatch '^[a-f0-9]{40}$' -or (& git -C $Repository rev-parse HEAD).Trim() -cne $Commit -or (& git -C $Repository status --porcelain)) { throw 'beta_gate_source_dirty' }
    $tree = (& git -C $Repository rev-parse 'HEAD^{tree}').Trim()
    if ($LASTEXITCODE -ne 0 -or $tree -cnotmatch '^[a-f0-9]{40}$') { throw 'beta_gate_source_tree_invalid' }
    $main = (& git -C $Repository ls-remote origin refs/heads/main).Split()[0]
    if ($LASTEXITCODE -ne 0 -or $main -cne $Commit) { throw 'beta_gate_main_moved' }
    if ([string]::IsNullOrWhiteSpace($env:GITHUB_TOKEN)) { throw 'beta_gate_token_missing' }
    $headers = @{ Authorization = 'Bearer ' + $env:GITHUB_TOKEN; Accept = 'application/vnd.github+json'; 'X-GitHub-Api-Version' = '2022-11-28' }
    $response = Invoke-RestMethod -Uri ('https://api.github.com/repos/Mina1399-web/PC-Agent/commits/' + $Commit + '/check-runs?per_page=100') -Headers $headers -Method Get
    $checks = @($response.check_runs)
    foreach ($required in @('windows-review', 'Analyze (actions)', 'Analyze (csharp)', 'Analyze (python)')) {
        $latest = @($checks | Where-Object { $_.name -ceq $required } | Sort-Object id -Descending | Select-Object -First 1)
        if ($latest.Count -ne 1 -or $latest[0].head_sha -cne $Commit -or $latest[0].status -cne 'completed' -or $latest[0].conclusion -cne 'success') { throw ('beta_gate_check_not_green_' + ($required -replace '[^a-z]+','_')) }
    }
    @{ status='PASS'; sourceCommit=$Commit; sourceTree=$tree; mainRef=$main; requiredChecks=@('windows-review','Analyze (actions)','Analyze (csharp)','Analyze (python)'); artifactBuilt=$false } | ConvertTo-Json -Compress
    exit 0
} catch {
    $code = [string]$_.Exception.Message
    if ($code -notmatch '^beta_gate_[a-z_]+$') { $code = 'beta_gate_check_failed' }
    [Console]::Error.WriteLine($code)
    exit 1
}
