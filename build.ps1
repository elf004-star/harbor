param([string]$Sdk, [switch]$Test)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$framework = Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319'
$metadata = Join-Path $env:windir 'System32\WinMetadata'
$version = '1.0.4402.50'
$cache = Join-Path $env:TEMP "HarborBuild-$version"
New-Item -ItemType Directory -Force -Path $cache | Out-Null
if (!$Sdk) {
    $Sdk = Join-Path $cache 'WebView2'
    $zip = Join-Path $cache 'webview.zip'
    $url = "https://api.nuget.org/v3-flatcontainer/microsoft.web.webview2/$version/microsoft.web.webview2.$version.nupkg"
    if (!(Test-Path -LiteralPath $zip)) {
        Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $zip
    }
    if ((Get-FileHash -LiteralPath $zip).Hash -ne 'CE932A5FC2E49A050839434EEC3D31F8FF0B7CB8E2FFCC79CB541B256F4B1F2B') {
        throw 'Unexpected WebView2 package digest'
    }
    Expand-Archive -LiteralPath $zip -DestinationPath $Sdk -Force
}
$Sdk = (Get-Item -LiteralPath $Sdk).FullName
$sources = @(Get-ChildItem -LiteralPath "$root\src" -Filter '*.cs' | ForEach-Object FullName)
$refs = @("/r:$metadata\Windows.Networking.winmd", "/r:$metadata\Windows.Foundation.winmd",
          "/r:$framework\System.Runtime.dll", "/r:$framework\System.Runtime.WindowsRuntime.dll",
          "/r:$framework\System.Runtime.InteropServices.WindowsRuntime.dll")
$resources = @("/resource:$root\LICENSE,Harbor.LICENSE.txt")
foreach ($lib in 'Microsoft.Web.WebView2.Core.dll', 'Microsoft.Web.WebView2.WinForms.dll') {
    $refs += "/r:$Sdk\lib\net462\$lib"
    $resources += "/resource:$Sdk\lib\net462\$lib,$lib"
}
$resources += "/resource:$Sdk\runtimes\win-x64\native\WebView2Loader.dll,WebView2Loader.dll"
foreach ($asset in 'index.html', 'style.css', 'panel.js') {
    $resources += "/resource:$root\src\$asset,$asset"
}
foreach ($document in 'LICENSE.txt', 'NOTICE.txt') {
    $resources += "/resource:$Sdk\$document,$document"
}

Add-Type -AssemblyName System.Drawing
$bitmap = New-Object Drawing.Bitmap 64,64
$canvas = [Drawing.Graphics]::FromImage($bitmap)
$canvas.SmoothingMode = 'AntiAlias'
$brush = New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(4,149,128))
$canvas.FillEllipse($brush, 0, 0, 64, 64)
$pen = New-Object Drawing.Pen ([Drawing.Color]::White),4
$pen.StartCap = $pen.EndCap = 'Round'
$canvas.DrawArc($pen, 5, 15, 54, 54, 226, 88)
$canvas.DrawArc($pen, 13, 24, 38, 38, 226, 88)
$canvas.DrawArc($pen, 21, 33, 22, 22, 226, 88)
$canvas.FillEllipse([Drawing.Brushes]::White, 29, 42, 6, 6)
$icon = [Drawing.Icon]::FromHandle($bitmap.GetHicon())
$iconFile = Join-Path $cache 'harbor.ico'
$stream = [IO.File]::Create($iconFile)
try { $icon.Save($stream) }
finally {
    $stream.Dispose()
    $icon.Dispose()
    $bitmap.Dispose()
    $canvas.Dispose()
    $pen.Dispose()
    $brush.Dispose()
}
$flags = @('/nologo','/unsafe','/optimize+','/platform:x64','/codepage:65001')
if ($Test) {
    & "$framework\csc.exe" @flags @refs /target:exe /main:Harbor.Checks "/out:$cache\checks.exe" @sources "$root\tests\Checks.cs"
    if ($LASTEXITCODE) { throw 'Test build failed' }
    & "$cache\checks.exe"
    if ($LASTEXITCODE) { throw 'Checks failed' }
}
& "$framework\csc.exe" @flags @refs @resources /target:winexe "/win32icon:$iconFile" "/out:$root\Harbor.exe" @sources
if ($LASTEXITCODE) { throw 'Build failed' }
