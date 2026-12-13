$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$compiler = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$references = @(
    '/reference:System.Windows.Forms.dll'
    '/reference:System.Drawing.dll'
    '/reference:Microsoft.VisualBasic.dll'
    '/reference:System.Web.Extensions.dll'
    '/reference:Microsoft.Web.WebView2.Core.dll'
    '/reference:Microsoft.Web.WebView2.WinForms.dll'
)
& $compiler /nologo /platform:x64 /target:winexe /optimize+ /out:DeepCleaner.exe @references DeepCleaner.cs ThreeHeader.cs
if ($LASTEXITCODE -ne 0) { throw "C# compilation failed (exit $LASTEXITCODE)." }
