# Builds the Helios Threads example (samples/helios-threads) as a Helios bundle into artifacts/samples/helios-threads: a small C program with threads (pthreads)
# compiled twice, as wasm64 (Memory64) and as wasm32, and a page that times what the threads give and whether a 4.5 GB shared heap works.
#
# It needs an installed Emscripten (Manage Library > Providers installs one; or the folder a Helios framework install made) and the .NET SDK.
#
# Usage:  pwsh scripts/make-sample-threads.ps1 -Framework C:\hx\emscripten\<version> [-Out artifacts/samples/helios-threads]
param(
    [Parameter(Mandatory)][string]$Framework,
    [string]$Out = "artifacts/samples/helios-threads"
)
$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
$sample = Join-Path $repo "samples/helios-threads"
$out = Join-Path $repo $Out
$fw = (Resolve-Path $Framework).Path

function First($folder, $file) { Get-ChildItem $folder -Directory | ForEach-Object { Join-Path $_.FullName $file } | Where-Object { Test-Path $_ } | Select-Object -First 1 }
$python = First (Join-Path $fw "python") "python.exe"
$node = First (Join-Path $fw "node") "node.exe"
$emcc = Join-Path $fw "upstream/emscripten/emcc.py"
$config = Join-Path $fw ".emscripten"
if (-not ($python -and $node -and (Test-Path $emcc) -and (Test-Path $config))) { throw "$fw is not an installed Emscripten (no python, node, emcc.py or .emscripten)." }

$app = Join-Path $out "app"
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory -Force $app | Out-Null

# The compiler, twice. -pthread with a pool of 8 workers that exist before the first thread is asked for (so starting a thread never waits for the page).
$env:EMSDK = $fw.Replace('\', '/'); $env:EMSDK_NODE = $node; $env:EMSDK_PYTHON = $python; $env:EM_CONFIG = $config
$env:PATH = (@($fw, (Split-Path $node), (Split-Path $emcc)) -join ';') + ';' + $env:PATH
$exports = "_io_buffer,_start_job,_job_done,_job_result,_job_counter,_job_got_mb,_release_all,_heap_mb,_pointer_bits"
$common = @((Join-Path $sample "src/main.c"), "-O2", "--no-entry", "-pthread", "-sPTHREAD_POOL_SIZE=8", "-sMODULARIZE=1", "-sENVIRONMENT=web,worker",
    "-sALLOW_MEMORY_GROWTH=1", "-sINITIAL_MEMORY=64mb", "-sEXPORTED_FUNCTIONS=$exports", "-sEXPORTED_RUNTIME_METHODS=HEAPU8")
foreach ($build in @(@{ Name = "threads32"; Factory = "HeliosThreads32"; Extra = @("-sMAXIMUM_MEMORY=4gb") },
                     @{ Name = "threads64"; Factory = "HeliosThreads64"; Extra = @("-sMEMORY64=1", "-sMAXIMUM_MEMORY=16gb") })) {
    Write-Host "Compiling $($build.Name)..."
    & $python $emcc @common "-sEXPORT_NAME=$($build.Factory)" @($build.Extra) -o (Join-Path $app "$($build.Name).js")
    if ($LASTEXITCODE -ne 0) { throw "emcc failed for $($build.Name)" }
}

Copy-Item (Join-Path $sample "web/index.html") $app
Copy-Item (Join-Path $sample "NOTICE.txt") (Join-Path $app "NOTICES.txt")

Write-Host "Packing..."
dotnet run --project (Join-Path $repo "tools/Helios.Pack") -- $out --name "Helios Threads" --version "1.0.0" --publisher "Helios" --license CC0-1.0 `
    --terms https://creativecommons.org/publicdomain/zero/1.0/legalcode --source https://github.com/ramseur/helios `
    --entry app/index.html --build wasm64=app/threads64.wasm --build wasm32=app/threads32.wasm --notices app/NOTICES.txt
if ($LASTEXITCODE -ne 0) { throw "Helios.Pack did not accept the bundle" }
Write-Host "Done: $out"
