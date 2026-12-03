# Builds the Helios Big example (samples/helios-big) as a Helios bundle into artifacts/samples/helios-big: a small C program compiled twice,
# as wasm32 and as wasm64 (Memory64), a page that times both and reads a large generated data file in chunks, and the data file itself.
#
# It needs an installed Emscripten (Manage Library > Providers installs one; or the folder a Helios framework install made) and the .NET SDK.
# The data file is large (3 GB by default) and generated, so artifacts/ (ignored by git) is where it goes.
#
# Usage:  pwsh scripts/make-sample-big.ps1 -Framework C:\hx\emscripten\<version> [-Out artifacts/samples/helios-big] [-DataGb 3]
param(
    [Parameter(Mandatory)][string]$Framework,
    [string]$Out = "artifacts/samples/helios-big",
    [double]$DataGb = 3
)
$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
$sample = Join-Path $repo "samples/helios-big"
$out = Join-Path $repo $Out
$fw = (Resolve-Path $Framework).Path

function First($folder, $file) { Get-ChildItem $folder -Directory | ForEach-Object { Join-Path $_.FullName $file } | Where-Object { Test-Path $_ } | Select-Object -First 1 }
$python = First (Join-Path $fw "python") "python.exe"
$node = First (Join-Path $fw "node") "node.exe"
$emcc = Join-Path $fw "upstream/emscripten/emcc.py"
$config = Join-Path $fw ".emscripten"
if (-not ($python -and $node -and (Test-Path $emcc) -and (Test-Path $config))) { throw "$fw is not an installed Emscripten (no python, node, emcc.py or .emscripten)." }

# 1. The folders. The data file is kept between runs when it is already the right size.
$app = Join-Path $out "app"
$dataFile = Join-Path $app "data/world.bin"
$keep = $null
if (Test-Path $dataFile) { $keep = Join-Path $repo "artifacts/samples/world.bin.keep"; New-Item -ItemType Directory -Force (Split-Path $keep) | Out-Null; Move-Item $dataFile $keep -Force }
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory -Force (Join-Path $app "data") | Out-Null

# 2. The compiler, twice. The child process gets the framework's own Python, Node and settings.
$env:EMSDK = $fw.Replace('\', '/'); $env:EMSDK_NODE = $node; $env:EMSDK_PYTHON = $python; $env:EM_CONFIG = $config
$env:PATH = (@($fw, (Split-Path $node), (Split-Path $emcc)) -join ';') + ';' + $env:PATH
$exports = "_io_buffer,_verify_io,_bench_compute,_bench_memory,_release_all,_reserve_mb,_heap_mb,_pointer_bits"
$common = @((Join-Path $sample "src/main.c"), "-O2", "--no-entry", "-sMODULARIZE=1", "-sENVIRONMENT=web", "-sALLOW_MEMORY_GROWTH=1", "-sINITIAL_MEMORY=64mb", "-sEXPORTED_FUNCTIONS=$exports", "-sEXPORTED_RUNTIME_METHODS=HEAPU8")
foreach ($build in @(@{ Name = "big32"; Factory = "HeliosBig32"; Extra = @("-sMAXIMUM_MEMORY=4gb") },
                     @{ Name = "big64"; Factory = "HeliosBig64"; Extra = @("-sMEMORY64=1", "-sMAXIMUM_MEMORY=16gb") })) {
    Write-Host "Compiling $($build.Name)..."
    & $python $emcc @common "-sEXPORT_NAME=$($build.Factory)" @($build.Extra) -o (Join-Path $app "$($build.Name).js")
    if ($LASTEXITCODE -ne 0) { throw "emcc failed for $($build.Name)" }
}

# 3. The page, the helper and the notices.
Copy-Item (Join-Path $sample "web/index.html") $app
Copy-Item (Join-Path $repo "samples/helios-cache/helios-cache.js") $app
Copy-Item (Join-Path $sample "NOTICE.txt") (Join-Path $app "NOTICES.txt")

# 4. The data.
if ($keep -and (Get-Item $keep).Length -eq [long]($DataGb * 1GB - ([long]($DataGb * 1GB) % 4096))) { Move-Item $keep $dataFile; Write-Host "Kept the data file from the last run." }
else {
    if ($keep) { Remove-Item $keep -Force }
    Write-Host "Writing $DataGb GB of data..."
    dotnet run (Join-Path $sample "tools/make-data.cs") -- $dataFile $DataGb
    if ($LASTEXITCODE -ne 0) { throw "Writing the data failed" }
}

# 5. The manifest: Helios.Pack lists every file, and the data file in 16 MB chunks.
Write-Host "Packing..."
dotnet run --project (Join-Path $repo "tools/Helios.Pack") -- $out --name "Helios Big" --version "1.0.0" --publisher "Helios" --license CC0-1.0 `
    --terms https://creativecommons.org/publicdomain/zero/1.0/legalcode --source https://github.com/ramseur/helios `
    --entry app/index.html --build wasm64=app/big64.wasm --build wasm32=app/big32.wasm --notices app/NOTICES.txt
if ($LASTEXITCODE -ne 0) { throw "Helios.Pack did not accept the bundle" }
Write-Host "Done: $out"
