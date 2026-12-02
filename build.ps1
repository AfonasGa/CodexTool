param([string]$Output = 'CodexTool.exe')

$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'

Push-Location -LiteralPath $PSScriptRoot
try {
    $sources = @('CodexTool.cs', 'SessionActivity.cs', 'Dashboard.cs', 'Updater.cs', 'KeepAwake.cs', 'Telegram.cs', 'TraySignals.cs', 'TrayHookSetup.cs')
    $resources = @(
        '/resource:Dashboard.html,Dashboard.html',
        '/resource:Dashboard.css,Dashboard.css',
        '/resource:Dashboard.js,Dashboard.js',
        '/resource:rpc-brand.png,Dashboard.brand.png',
        '/resource:codex-preview.png,Dashboard.codex.png',
        '/resource:chatgpt-white.png,Dashboard.chatgpt.png'
    )
    foreach ($face in 'closed', 'recent', 'idle', 'working', 'success', 'error', 'approval') {
        $resources += "/resource:tray/$face.ico,Tray.$face.ico"
    }
    & $compiler /nologo /target:winexe /optimize+ /codepage:65001 /win32icon:CodexRPC.ico "/out:$Output" /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll /r:System.Security.dll @resources @sources
    if ($LASTEXITCODE -ne 0) { throw "Build failed with exit code $LASTEXITCODE." }
} finally {
    Pop-Location
}
