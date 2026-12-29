#Requires -Version 7.4
[CmdletBinding()]
param([Parameter(Mandatory)][string]$RepositoryRoot)
$ErrorActionPreference = 'Stop'
# Source-only reference scan. Never enumerate secret JSON/log/key contents.
$references = @(
    foreach ($area in @('tools', '.agent/commands', '.agent/deploy', '.agent/local')) {
        $directory = Join-Path $RepositoryRoot $area
        if (-not (Test-Path -LiteralPath $directory)) { continue }
        foreach ($file in Get-ChildItem -LiteralPath $directory -Recurse -File -Include *.ps1,*.psm1) {
            if ($file.FullName -match '[\\/]security-remediation[\\/]') { continue }
            if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'SOURCE_REPARSE_REJECTED' }
            $tokens = $null; $errors = $null
            $ast = [Management.Automation.Language.Parser]::ParseFile($file.FullName, [ref]$tokens, [ref]$errors)
            if ($errors.Count) { throw 'SOURCE_PARSE_REJECTED' }
            foreach ($literal in $ast.FindAll({ param($node) $node -is [Management.Automation.Language.StringConstantExpressionAst] }, $true)) {
                if ($literal.Value -match '(?i)generated-credentials[^\s]*\.json$') {
                    [pscustomobject]@{ path = $file.FullName; line = $literal.Extent.StartLineNumber }
                }
            }
        }
    }
)
if ($references.Count) {
    $references | ConvertTo-Json -Compress
    throw 'HISTORICAL_PLAINTEXT_REFERENCE_REJECTED'
}
Write-Output 'PASS: source-only inventory has no historical plaintext credential file dependency.'
