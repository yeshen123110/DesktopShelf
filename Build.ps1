$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$wpf = Join-Path $framework 'WPF'
$app = Join-Path $PSScriptRoot 'DesktopShelf.exe'
$compilerArgs = @(
    '/nologo', '/optimize+', '/target:winexe', '/platform:anycpu',
    "/out:$app", "/win32manifest:$PSScriptRoot\app.manifest",
    "/resource:$PSScriptRoot\Sidebar.xaml,DesktopShelf.Sidebar.xaml",
    "/resource:$PSScriptRoot\AppPicker.xaml,DesktopShelf.AppPicker.xaml",
    "/resource:$PSScriptRoot\Theme.xaml,DesktopShelf.Theme.xaml",
    "/reference:$framework\System.Drawing.dll",
    "/reference:$framework\System.Windows.Forms.dll",
    "/reference:$wpf\WindowsBase.dll",
    "/reference:$wpf\PresentationCore.dll",
    "/reference:$wpf\PresentationFramework.dll",
    "/reference:$framework\System.Xaml.dll",
    "$PSScriptRoot\Program.cs", "$PSScriptRoot\Sidebar.cs", "$PSScriptRoot\ShellDesktop.cs",
    "$PSScriptRoot\ShelfLayout.cs", "$PSScriptRoot\AppPicker.cs", "$PSScriptRoot\Sidebar.Customize.cs"
)
& (Join-Path $framework 'csc.exe') @compilerArgs
if ($LASTEXITCODE -ne 0) { throw "DesktopShelf compilation failed ($LASTEXITCODE)." }
Write-Output $app
