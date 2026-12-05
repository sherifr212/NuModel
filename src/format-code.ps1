# Formats the codebase the same way as the other repositories:
#   1. Code Butler reorganizes and sorts the members of every C# file.
#   2. dotnet format applies src/.editorconfig (whitespace, code style, analyzers).
#
# Usage (from anywhere):
#   ./src/format-code.ps1          format everything
#   ./src/format-code.ps1 -Check   change nothing; fail if dotnet format would change a file
#
# Needs the Code Butler global tool:  dotnet tool install -g code-butler   (update: dotnet tool update -g code-butler)
param([switch]$Check)

$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $solution = 'NuModel.slnx'

    if ($Check) {
        # Whitespace and code style only: analyzer (CA) findings are build warnings, and some have no automatic fix.
        Write-Host 'Checking formatting (dotnet format whitespace + style --verify-no-changes)...'
        dotnet format whitespace $solution --verify-no-changes
        $ws = $LASTEXITCODE
        dotnet format style $solution --verify-no-changes
        if ($ws -ne 0 -or $LASTEXITCODE -ne 0) { throw 'Formatting issues found. Run ./src/format-code.ps1 to fix them.' }
        Write-Host 'Formatting is clean.'
        return
    }

    if (-not (Get-Command dotnet-code-butler -ErrorAction SilentlyContinue)) {
        throw 'Code Butler is not installed. Run: dotnet tool install -g code-butler'
    }

    # Code Butler takes one C# file at a time (given a solution it does nothing).
    Write-Host 'Running Code Butler (reorganizing members)...'
    Get-ChildItem -Recurse -Filter *.cs |
        Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' } |
        ForEach-Object {
            dotnet-code-butler $_.FullName
            if ($LASTEXITCODE -ne 0) { throw "Code Butler failed on $($_.FullName)" }
        }

    Write-Host 'Running dotnet format (enforcing syntax & spacing)...'
    dotnet format $solution
    if ($LASTEXITCODE -ne 0) { throw 'dotnet format failed.' }

    Write-Host 'Formatting pipeline complete.'
}
finally {
    Pop-Location
}
