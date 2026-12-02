param([string]$ExecutablePath = (Join-Path $PSScriptRoot 'CodexTool.exe'))

$ErrorActionPreference = 'Stop'
$executable = (Resolve-Path -LiteralPath $ExecutablePath).Path
if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) { throw 'CodexTool.exe was not found.' }
$codexDirectory = if ($env:CODEX_HOME) { $env:CODEX_HOME } else { Join-Path $env:USERPROFILE '.codex' }
$null = New-Item -ItemType Directory -Path $codexDirectory -Force
$config = Join-Path $codexDirectory 'hooks.json'
$existing = Test-Path -LiteralPath $config -PathType Leaf
$document = if ($existing) { Get-Content -LiteralPath $config -Raw | ConvertFrom-Json } else { [pscustomobject]@{} }
if ($null -eq $document -or $document -isnot [pscustomobject]) { throw 'hooks.json must contain a JSON object.' }
if (-not $document.PSObject.Properties['hooks']) {
    $document | Add-Member -NotePropertyName hooks -NotePropertyValue ([pscustomobject]@{})
}
if ($document.hooks -isnot [pscustomobject]) { throw 'The hooks property must be a JSON object.' }

$commandText = "& '" + $executable.Replace("'", "''") + "' --tray-hook"
$encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($commandText))
$command = "powershell.exe -NoProfile -NonInteractive -EncodedCommand $encoded"
$marker = 'Codex Tool tray signal'
$changed = $false
foreach ($event in 'PermissionRequest', 'PostToolUse', 'Stop', 'Interrupt', 'UserPromptSubmit') {
    $group = $document.hooks.PSObject.Properties[$event]
    $groups = if ($group) { @($group.Value) } else { @() }
    $ours = @($groups | Where-Object { $_.hooks.Count -eq 1 -and $_.hooks[0].statusMessage -eq $marker })
    if ($ours.Count -eq 1 -and $ours[0].hooks[0].command -eq $command) { continue }
    $groups = @($groups | Where-Object { $_ -notin $ours })
    $groups += [pscustomobject]@{ hooks = @([pscustomobject]@{
        type = 'command'; command = $command; timeout = 5; statusMessage = $marker
    }) }
    $document.hooks | Add-Member -NotePropertyName $event -NotePropertyValue $groups -Force
    $changed = $true
}

if ($changed) {
    $temporary = Join-Path $codexDirectory ('tray-hooks-' + [guid]::NewGuid().ToString('N') + '.json')
    try {
        [IO.File]::WriteAllText($temporary, ($document | ConvertTo-Json -Depth 100), [Text.UTF8Encoding]::new($false))
        if ($existing) {
            $backup = $config + '.before-codex-tool-' + [guid]::NewGuid().ToString('N') + '.bak'
            [IO.File]::Replace($temporary, $config, $backup)
            "Backup: $backup"
        } else { [IO.File]::Move($temporary, $config) }
    } finally {
        if (Test-Path -LiteralPath $temporary -PathType Leaf) { Remove-Item -LiteralPath $temporary }
    }
}
"Codex Tool notification hooks: $config"
'Review and trust the Codex Tool hooks in Codex before using them.'
