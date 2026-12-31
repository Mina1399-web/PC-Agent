#requires -Version 7.0
[CmdletBinding(DefaultParameterSetName='Hosted')]
param(
    [Parameter(Mandatory)][string]$Repository,
    [Parameter(Mandatory)][string]$Commit,
    [Parameter(ParameterSetName='InternalLocal',Mandatory)][switch]$InternalLocal
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
try {
    if ($InternalLocal) {
        if ($env:GITHUB_ACTIONS -ceq 'true') { throw 'beta_gate_internal_local_on_hosted' }
    } elseif ($env:GITHUB_EVENT_NAME -cne 'workflow_dispatch' -or $env:GITHUB_REF -cne 'refs/heads/main' -or $env:GITHUB_REPOSITORY -cne 'Mina1399-web/PC-Agent') { throw 'beta_gate_context_invalid' }
    if ($Commit -cnotmatch '^[a-f0-9]{40}$' -or (& git -C $Repository rev-parse HEAD).Trim() -cne $Commit -or (& git -C $Repository status --porcelain)) { throw 'beta_gate_source_dirty' }
    $tree = (& git -C $Repository rev-parse 'HEAD^{tree}').Trim()
    if ($LASTEXITCODE -ne 0 -or $tree -cnotmatch '^[a-f0-9]{40}$') { throw 'beta_gate_source_tree_invalid' }
    $main = (& git -C $Repository ls-remote origin refs/heads/main).Split()[0]
    if ($LASTEXITCODE -ne 0 -or $main -cne $Commit) { throw 'beta_gate_main_moved' }
    if ($InternalLocal) {
        $localBranch = (& git -C $Repository branch --show-current).Trim()
        if ($LASTEXITCODE -ne 0 -or $localBranch -cne 'main') { throw 'beta_gate_internal_main_branch_required' }
    }
    $token = $env:GITHUB_TOKEN
    if ($InternalLocal -and [string]::IsNullOrWhiteSpace($token)) { $token = $env:GH_TOKEN }
    if ($InternalLocal -and [string]::IsNullOrWhiteSpace($token)) {
        $gh = Get-Command gh -ErrorAction SilentlyContinue
        if ($null -eq $gh) { throw 'beta_gate_token_missing' }
        $token = (& $gh.Source auth token --hostname github.com 2>$null | Out-String).Trim()
        if ($LASTEXITCODE -ne 0) { $token = '' }
    }
    if ([string]::IsNullOrWhiteSpace($token)) { throw 'beta_gate_token_missing' }
    $headers = @{ Authorization = 'Bearer ' + $token; Accept = 'application/vnd.github+json'; 'X-GitHub-Api-Version' = '2022-11-28' }
    if (-not $InternalLocal) {
        $environment = Invoke-RestMethod -Uri 'https://api.github.com/repos/Mina1399-web/PC-Agent/environments/unsigned-beta-artifact' -Headers $headers -Method Get
        $reviewRules = @($environment.protection_rules | Where-Object { $_.type -ceq 'required_reviewers' })
        $reviewers = if ($reviewRules.Count -eq 1) { @($reviewRules[0].reviewers | ForEach-Object { $_.reviewer.login }) } else { @() }
        if ($environment.can_admins_bypass -ne $false -or $reviewRules.Count -ne 1 -or 'Mina1399-web' -cnotin $reviewers) { throw 'beta_gate_environment_unprotected' }
        $branchResponse = Invoke-RestMethod -Uri 'https://api.github.com/repos/Mina1399-web/PC-Agent/environments/unsigned-beta-artifact/deployment-branch-policies?per_page=100' -Headers $headers -Method Get
        $branches = @($branchResponse.branch_policies | ForEach-Object { $_.name })
        if ($branches.Count -ne 1 -or $branches[0] -cne 'main') { throw 'beta_gate_branch_policy_invalid' }
    }
    $runResponse = Invoke-RestMethod -Uri ('https://api.github.com/repos/Mina1399-web/PC-Agent/actions/runs?head_sha=' + $Commit + '&per_page=100') -Headers $headers -Method Get
    $runs = @($runResponse.workflow_runs)
    foreach ($requiredWorkflow in @('Public review build', 'CodeQL Advanced')) {
        $latestRun = @($runs | Where-Object { $_.name -ceq $requiredWorkflow -and $_.head_sha -ceq $Commit -and $_.head_branch -ceq 'main' -and $_.event -ceq 'push' } | Sort-Object id -Descending | Select-Object -First 1)
        if ($latestRun.Count -ne 1 -or $latestRun[0].status -cne 'completed' -or $latestRun[0].conclusion -cne 'success') { throw ('beta_gate_workflow_not_green_' + ($requiredWorkflow -replace '[^a-z]+','_')) }
    }
    $response = Invoke-RestMethod -Uri ('https://api.github.com/repos/Mina1399-web/PC-Agent/commits/' + $Commit + '/check-runs?per_page=100') -Headers $headers -Method Get
    $checks = @($response.check_runs)
    foreach ($required in @('windows-review', 'Analyze (actions)', 'Analyze (csharp)', 'Analyze (python)')) {
        $latest = @($checks | Where-Object { $_.name -ceq $required } | Sort-Object id -Descending | Select-Object -First 1)
        if ($latest.Count -ne 1 -or $latest[0].app.slug -cne 'github-actions' -or $latest[0].head_sha -cne $Commit -or $latest[0].status -cne 'completed' -or $latest[0].conclusion -cne 'success') { throw ('beta_gate_check_not_green_' + ($required -replace '[^a-z]+','_')) }
    }
    if ($InternalLocal) {
        @{ status='PASS'; channel='internal-local'; sourceCommit=$Commit; sourceTree=$tree; mainRef=$main; artifactUpload=false; releasePublication=false; requiredWorkflows=@('Public review build','CodeQL Advanced'); requiredChecks=@('windows-review','Analyze (actions)','Analyze (csharp)','Analyze (python)'); artifactBuilt=$false } | ConvertTo-Json -Compress
    } else {
        @{ status='PASS'; sourceCommit=$Commit; sourceTree=$tree; mainRef=$main; environment='unsigned-beta-artifact'; environmentReviewer='Mina1399-web'; adminBypass=$false; deploymentBranches=@('main'); requiredWorkflows=@('Public review build','CodeQL Advanced'); requiredChecks=@('windows-review','Analyze (actions)','Analyze (csharp)','Analyze (python)'); artifactBuilt=$false } | ConvertTo-Json -Compress
    }
    exit 0
} catch {
    $code = [string]$_.Exception.Message
    if ($code -notmatch '^beta_gate_[a-z_]+$') { $code = 'beta_gate_check_failed' }
    [Console]::Error.WriteLine($code)
    exit 1
}
