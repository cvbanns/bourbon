param(
    [ValidateSet('linear','segmented1p','segmented10p','normal','sosd_books','sosd_osm','sosd_wiki')]
    [string[]]$Dataset = @('linear','segmented1p','segmented10p','normal'),
    [int]$Records = 64000000,
    [int]$Lookups = 10000000,
    [int]$Rounds = 1,
    [switch]$PrewarmCache,
    [string]$OutputDirectory = (Join-Path $PSScriptRoot 'benchmark-results')
)
$ErrorActionPreference = 'Stop'
function Invoke-Docker {
    & docker @args
    if ($LASTEXITCODE -ne 0) { throw "Docker command failed with exit code $LASTEXITCODE." }
}
$os = Invoke-Docker info --format '{{.OSType}}'
if ($os -ne 'linux') { throw 'Docker must be running in Linux containers mode.' }
$out = (New-Item -ItemType Directory -Path $OutputDirectory -Force).FullName
$image = 'bourbon-paper-scale:ubuntu-24.04'
Invoke-Docker build -t $image $PSScriptRoot
foreach ($name in $Dataset) {
    $run = (New-Item -ItemType Directory -Path (Join-Path $out $name)).FullName
    $prewarm = if ($PrewarmCache) { '1' } else { '0' }
    Invoke-Docker run --rm --env "RECORDS=$Records" --env "LOOKUPS=$Lookups" --env "ROUNDS=$Rounds" --env "PREWARM_CACHE=$prewarm" `
        --mount "type=bind,source=$PSScriptRoot,target=/source,readonly" `
        --mount "type=bind,source=$run,target=/results" `
        $image $name /tmp/bourbon /results
}
