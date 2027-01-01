# Downloads a PINNED Fixed Version WebView2 Runtime and makes the web views of the process use it (WEBVIEW2_BROWSER_EXECUTABLE_FOLDER), so the
# Tests.WebView tests run on the same runtime every time, whatever the build agent has installed (the Windows agents have none, and every test
# times out without one) and whatever Microsoft serves as the Evergreen runtime that day.
#
# The version is the runtime that goes with the WebView2 SDK of the repository: Microsoft.Web.WebView2 1.0.4370.26 in Directory.Packages.props
# (build 4370) <-> runtime 158.0.4370.45. When the package is updated, update $RuntimeVersion and the urls below (the links are in the
# "Fixed Version" section of https://developer.microsoft.com/microsoft-edge/webview2/).
#
# Usage (a PowerShell step of the pipeline, before the tests):  ./tests/Tests.WebView/scripts/install-webview2-runtime.ps1
# Optional:  -Destination <folder>  where the runtime is extracted (put it in the pipeline cache, keyed on this script, to skip the 300 MB download)
param(
    [string] $Destination = $(if ($env:AGENT_TOOLSDIRECTORY) { Join-Path $env:AGENT_TOOLSDIRECTORY 'webview2-runtime' } else { Join-Path $env:TEMP 'webview2-runtime' })
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue' # Invoke-WebRequest is much faster without the progress bar

$RuntimeVersion = '158.0.4370.45'
$Cabs = @{
    'x64'   = 'https://msedge.sf.dl.delivery.mp.microsoft.com/filestreamingservice/files/4fe269a2-de5a-488b-b6a0-9d9a42d641b8/Microsoft.WebView2.FixedVersionRuntime.158.0.4370.45.x64.cab'
    'arm64' = 'https://msedge.sf.dl.delivery.mp.microsoft.com/filestreamingservice/files/c1261e7b-e4ea-4c30-b939-e7551d5996c1/Microsoft.WebView2.FixedVersionRuntime.158.0.4370.45.arm64.cab'
}

$architecture = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') { 'arm64' } else { 'x64' }
$runtimeFolder = Join-Path $Destination "$RuntimeVersion-$architecture"

function Find-Runtime([string] $folder) {
    # the cab extracts into a folder named after the runtime, that holds msedgewebview2.exe
    $exe = Get-ChildItem -Path $folder -Filter 'msedgewebview2.exe' -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($exe) { return $exe.Directory.FullName }
    return $null
}

$runtimePath = Find-Runtime $runtimeFolder
if ($runtimePath) {
    Write-Host "WebView2 runtime $RuntimeVersion ($architecture) found in $runtimePath"
} else {
    New-Item -ItemType Directory -Force -Path $runtimeFolder | Out-Null
    $cab = Join-Path $env:TEMP "Microsoft.WebView2.FixedVersionRuntime.$RuntimeVersion.$architecture.cab"

    $attempt = 0
    while ($true) {
        try {
            $attempt++
            Write-Host "Downloading WebView2 runtime $RuntimeVersion ($architecture), attempt $attempt..."
            Invoke-WebRequest -Uri $Cabs[$architecture] -OutFile $cab
            break
        } catch {
            if ($attempt -ge 3) { throw }
            Start-Sleep -Seconds (10 * $attempt)
        }
    }

    Write-Host "Extracting it to $runtimeFolder..."
    & expand.exe $cab "-F:*" $runtimeFolder | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "Extracting $cab failed with exit code $LASTEXITCODE"
    }
    Remove-Item $cab -Force

    $runtimePath = Find-Runtime $runtimeFolder
    if (-not $runtimePath) {
        throw "msedgewebview2.exe was not found in $runtimeFolder after extracting the runtime"
    }
}

# Fail here, not in every test, when it is not the pinned version
$installedVersion = (Get-Item (Join-Path $runtimePath 'msedgewebview2.exe')).VersionInfo.ProductVersion
if ($installedVersion -ne $RuntimeVersion) {
    throw "Expected WebView2 runtime $RuntimeVersion but $runtimePath has $installedVersion"
}

# The web views read it when they create their environment (the pipeline variable is for the steps that follow, the environment variable for this process)
$env:WEBVIEW2_BROWSER_EXECUTABLE_FOLDER = $runtimePath
Write-Host "##vso[task.setvariable variable=WEBVIEW2_BROWSER_EXECUTABLE_FOLDER]$runtimePath"
Write-Host "WebView2 runtime $installedVersion will be used from $runtimePath"
