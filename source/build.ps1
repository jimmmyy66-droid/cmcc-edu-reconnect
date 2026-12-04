param([string]$Output = (Join-Path (Split-Path -Parent $PSScriptRoot) 'CMCC-EDU.exe'))

$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319'
$metadata = Join-Path $env:WINDIR 'System32\WinMetadata'
$gac = Join-Path $env:WINDIR 'Microsoft.NET\assembly\GAC_MSIL\System.Runtime'
$runtime = Get-ChildItem -LiteralPath $gac -Filter System.Runtime.dll -Recurse |
    Select-Object -First 1 -ExpandProperty FullName
if (-not $runtime) { throw 'System.Runtime.dll was not found.' }

$options = @(
    '/nologo', '/utf8output', '/codepage:65001', '/target:winexe', '/langversion:5', '/platform:anycpu', '/optimize+', '/warn:4',
    "/out:$Output", '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll',
    '/r:System.Security.dll', '/r:System.Xml.Linq.dll', '/r:Microsoft.CSharp.dll',
    "/r:$runtime", "/r:$framework\System.Runtime.WindowsRuntime.dll",
    "/r:$metadata\Windows.Networking.winmd", "/r:$metadata\Windows.Foundation.winmd",
    (Join-Path $PSScriptRoot 'CampusNetwork.cs'),
    (Join-Path $PSScriptRoot 'Background.cs'),
    (Join-Path $PSScriptRoot 'Program.cs')
)
& (Join-Path $framework 'csc.exe') @options
if ($LASTEXITCODE -ne 0) { throw "Compilation failed (exit $LASTEXITCODE)." }
