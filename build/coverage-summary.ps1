# Prints the line coverage of each assembly from the Cobertura files found under a folder (dotnet test
# --collect:"XPlat Code Coverage"), and adds it to the GitHub job summary when there is one.
# Usage:  ./build/coverage-summary.ps1 TestResults
param([Parameter(Mandatory = $true)][string]$Folder)
$ErrorActionPreference = "Stop"

$files = Get-ChildItem $Folder -Recurse -Filter "coverage.cobertura.xml"
if ($files.Count -eq 0) { throw "no coverage file under $Folder" }

$rows = foreach ($file in $files) {
    [xml]$report = Get-Content $file.FullName -Raw
    foreach ($package in $report.coverage.packages.package) {
        $lines = @($package.classes.class.lines.line)
        $covered = @($lines | Where-Object { [int]$_.hits -gt 0 }).Count
        [pscustomobject]@{ Assembly = $package.name; Lines = $lines.Count; Covered = $covered }
    }
}

$text = @("| Assembly | Lines | Covered | % |", "|---|---:|---:|---:|")
foreach ($group in $rows | Group-Object Assembly | Sort-Object Name) {
    $lines = ($group.Group | Measure-Object Lines -Sum).Sum
    $covered = ($group.Group | Measure-Object Covered -Sum).Sum
    $percent = if ($lines -gt 0) { [math]::Round(100.0 * $covered / $lines, 1) } else { 0 }
    $text += "| $($group.Name) | $lines | $covered | $percent |"
}
$text | Write-Host
if ($env:GITHUB_STEP_SUMMARY) {
    "## Line coverage" | Out-File $env:GITHUB_STEP_SUMMARY -Append -Encoding utf8
    $text | Out-File $env:GITHUB_STEP_SUMMARY -Append -Encoding utf8
}
