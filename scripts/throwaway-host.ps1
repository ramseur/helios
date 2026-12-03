# SPDX-License-Identifier: BUSL-1.1
# Starts a throwaway Helios for tests by hand (the JavaScript coverage run, a live try in a browser), never the real one:
# its own data under data/throwaway/<Name> (data/ is gitignored), its own port and app ports, Development mode from the repository root,
# the first admin set up with a generated test password written to data/throwaway/<Name>/sign-in.txt (never printed),
# and the Helios Check test app added with the admin's statement. Build first (dotnet build src/Helios.Host).
#   pwsh scripts/throwaway-host.ps1 [-Name jscov] [-Port 5391] [-AppPorts 5395-5399] [-Release] [-ExtraEnv 'NAME=value;NAME=value']
# -Release runs the Release build (dotnet build -c Release src/Helios.Host first), which is what to measure. -ExtraEnv sets more environment settings for the host only
# (for example 'Helios__RequestsPerMinute=0;Helios__SignInsPerMinute=1000' for a load test, or 'DOTNET_gcServer=0'). The process id is also written to <data folder>/pid.txt.
# Stop it by the process id it prints, never by name (the real Helios may be running from the same build).
param([string]$Name = 'jscov', [int]$Port = 5391, [string]$AppPorts = '5395-5399', [switch]$Release, [string]$ExtraEnv = '')
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$config = if ($Release) { 'Release' } else { 'Debug' }
$exe = Join-Path $repo "src\Helios.Host\bin\$config\net10.0\Helios.Host.exe"
if (-not (Test-Path $exe)) { throw "Not built: $exe. Run: dotnet build -c $config src/Helios.Host" }
$hostDir = Join-Path $repo "data\throwaway\$Name"
$base = "http://localhost:$Port"
if ((Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue)) { throw "Port $Port is in use. Stop that host first (by its process id) or pick another port." }
if (Test-Path $hostDir) { Remove-Item $hostDir -Recurse -Force }
New-Item -ItemType Directory $hostDir | Out-Null

$pw = 'tw-' + (-join ((48..57) + (97..122) | Get-Random -Count 16 | ForEach-Object { [char]$_ }))
"user name: admin`r`npassword: $pw`r`nhost: $base (throwaway Helios '$Name'; not the real one)" | Set-Content "$hostDir\sign-in.txt" -Encoding ascii

$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:Helios__DatabasePath = "$hostDir\data\helios.db"
$env:Helios__DefaultAppPorts = $AppPorts
$extra = @()
foreach ($pair in ($ExtraEnv -split ';' | Where-Object { $_ -match '=' })) { $k, $v = $pair -split '=', 2; Set-Item "Env:$k" $v; $extra += $k }
Start-Process -FilePath $exe -ArgumentList @('--urls', $base) -WorkingDirectory $repo -WindowStyle Hidden -RedirectStandardOutput "$hostDir\out.txt" -RedirectStandardError "$hostDir\err.txt" | Out-Null
Remove-Item Env:Helios__DatabasePath; Remove-Item Env:Helios__DefaultAppPorts
foreach ($k in $extra) { Remove-Item "Env:$k" }
for ($i = 0; $i -lt 80; $i++) { Start-Sleep -Milliseconds 500; if ((curl.exe -s -o NUL -w '%{http_code}' "$base/Login") -ne '000') { break } }

function Page($jar, $path) { curl.exe -s -b $jar -c $jar "$base$path" }
function Token($html) { [System.Net.WebUtility]::HtmlDecode([regex]::Match($html, 'name="__RequestVerificationToken"[^>]*value="([^"]+)"').Groups[1].Value) }
function Submit($jar, $pagePath, $postPath, $fields) {
    $t = Token (Page $jar $pagePath)
    $a = @('-s', '-o', 'NUL', '-w', '%{http_code}', '-b', $jar, '-c', $jar, '--data-urlencode', "__RequestVerificationToken=$t")
    foreach ($f in $fields) { $a += @('--data-urlencode', "$($f[0])=$($f[1])") }
    curl.exe @a "$base$postPath"
}
$j = "$hostDir\jar.txt"
$code = (Get-Content "$hostDir\data\setup-code.txt" -Raw).Trim()
"setup: " + (Submit $j '/Setup' '/Setup' @(@('Input.SetupCode', $code), @('Input.UserName', 'admin'), @('Input.Password', $pw), @('Input.ConfirmPassword', $pw), @('Input.AcceptTerms', 'true')))
"Helios Check added: " + (Submit $j '/Admin/Library/Catalog' '/Admin/Library/Catalog?handler=AddSample' @())
"statement: " + (Submit $j '/Entitlement?appId=1' '/Entitlement?appId=1' @(, @('Owns', 'true')))
Remove-Item $j
$hostPid = (Get-NetTCPConnection -LocalPort $Port -State Listen | Select-Object -First 1).OwningProcess
$hostPid | Set-Content "$hostDir\pid.txt" -Encoding ascii
"$base is up. Process id: $hostPid. Sign-in: $hostDir\sign-in.txt"
