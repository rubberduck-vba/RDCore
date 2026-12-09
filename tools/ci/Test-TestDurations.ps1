#Requires -Version 7.2
# reports the tests continuous integration runs that are not fast: reads the results of the Debug and the Release run (.trx files) and gives a warning
# for each test outside the Slow category that took longer than the limit in both runs, and the job summary lists those over the threshold in both. It
# never fails the job: a slow runner is no fault of the change, so a new slow test shows up in review, where it is marked
# [TestCategory(TestCategories.Slow)] (RDCore.Tests/TestCategories.cs) or made faster. A test slow in one run only was slowed by the runner, not by its
# own work, so the faster of its two runs is what counts.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$DebugResults,
    [Parameter(Mandatory)][string]$ReleaseResults,
    [int]$LimitMilliseconds = 1000,
    [int]$WarningMilliseconds = 200
)

$ErrorActionPreference = "Stop"

# the duration of each result of the .trx files under the folder, by its class and its name (a data row's name includes its row)
function Read-Durations([string]$Folder) {
    $durations = @{}
    $files = @(Get-ChildItem $Folder -Recurse -Filter *.trx)
    if ($files.Count -eq 0) {
        throw "no .trx file under $Folder."
    }

    foreach ($file in $files) {
        [xml]$run = Get-Content -Raw $file.FullName
        $classes = @{}
        foreach ($test in $run.TestRun.TestDefinitions.UnitTest) {
            $classes[$test.id] = $test.TestMethod.className
        }

        foreach ($result in $run.TestRun.Results.UnitTestResult) {
            if ($result.duration) {
                $duration = [TimeSpan]::Parse($result.duration, [cultureinfo]::InvariantCulture)
                $durations["$($classes[$result.testId])`t$($result.testName)"] = $duration.TotalMilliseconds
            }
        }
    }

    $durations
}

$InDebug = Read-Durations $DebugResults
$InRelease = Read-Durations $ReleaseResults

$Faster = foreach ($key in $InDebug.Keys) {
    if ($InRelease.ContainsKey($key)) {
        $class, $name = $key -split "`t", 2
        [pscustomobject]@{ Milliseconds = [math]::Round([math]::Min($InDebug[$key], $InRelease[$key])); Class = $class; Name = $name }
    }
}

$Slow = @($Faster | Where-Object Milliseconds -gt $WarningMilliseconds | Sort-Object Milliseconds -Descending)
$OverTheLimit = @($Slow | Where-Object Milliseconds -gt $LimitMilliseconds)

foreach ($test in $OverTheLimit) {
    Write-Host "::warning::$($test.Milliseconds) ms in both runs: $($test.Class) $($test.Name) (mark it Slow, or make it faster)"
}

$Summary = @(
    "### Test durations"
    ""
    ("$(@($Faster).Count) tests ran in both runs. Outside the Slow category, $($OverTheLimit.Count) took over $LimitMilliseconds ms in both runs, " +
        "and $($Slow.Count) over $WarningMilliseconds ms.")
)
if ($Slow.Count -gt 0) {
    $Summary += @("", "| ms (faster run) | Class | Test |", "|---:|---|---|")
    $Summary += $Slow | Select-Object -First 50 | ForEach-Object { "| $($_.Milliseconds) | $($_.Class) | $($_.Name -replace '\|', '\|') |" }
}

$Summary | Write-Host
if ($env:GITHUB_STEP_SUMMARY) {
    $Summary | Add-Content -Path $env:GITHUB_STEP_SUMMARY -Encoding utf8
}
