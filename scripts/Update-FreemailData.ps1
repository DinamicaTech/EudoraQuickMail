param(
    [ValidatePattern('^[0-9a-fA-F]{40}$')]
    [string]$Commit = '5d69d4e6f03564c9083e3b669228479ba7d520f6'
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$destination = [IO.Path]::GetFullPath((Join-Path $repositoryRoot 'QuickMail/Assets/EmailDomains'))
$expected = [IO.Path]::GetFullPath((Join-Path $repositoryRoot 'QuickMail/Assets'))
if (-not $destination.StartsWith($expected + [IO.Path]::DirectorySeparatorChar,
        [StringComparison]::OrdinalIgnoreCase)) {
    throw 'The destination is outside QuickMail/Assets.'
}

$base = "https://raw.githubusercontent.com/willwhite/freemail/$Commit/data/"
$snapshots = @{}
foreach ($name in @('free.txt', 'disposable.txt')) {
    $response = Invoke-WebRequest -Uri ($base + $name) -UseBasicParsing -TimeoutSec 60
    $domains = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($raw in ($response.Content -split "`n")) {
        $domain = $raw.Trim().ToLowerInvariant()
        if ($domain.Contains('.') -and [Uri]::CheckHostName($domain) -eq [UriHostNameType]::Dns) {
            [void]$domains.Add($domain)
        }
    }
    $minimum = if ($name -eq 'free.txt') { 4000 } else { 80000 }
    if ($domains.Count -lt $minimum) {
        throw "The downloaded $name has only $($domains.Count) valid domains; no files were changed."
    }
    $snapshots[$name] = @($domains | Sort-Object)
}

[IO.Directory]::CreateDirectory($destination) | Out-Null
$encoding = [Text.UTF8Encoding]::new($false)
foreach ($name in @('free.txt', 'disposable.txt')) {
    $path = Join-Path $destination $name
    [IO.File]::WriteAllLines($path, [string[]]$snapshots[$name], $encoding)
    Write-Output "$name`: $($snapshots[$name].Count) domains"
}
[IO.File]::WriteAllText((Join-Path $destination 'UPSTREAM-COMMIT.txt'), "$Commit`n", $encoding)
