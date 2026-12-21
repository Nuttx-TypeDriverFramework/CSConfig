[CmdletBinding(SupportsShouldProcess, DefaultParameterSetName = 'Register')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Register')]
    [string] $EditorPath,

    [Parameter(Mandatory, ParameterSetName = 'Unregister')]
    [switch] $Unregister
)

$ErrorActionPreference = 'Stop'
$progId = 'CSConfig.Document'
$classes = 'HKCU:\Software\Classes'
$openWith = "$classes\.csconfig\OpenWithProgids"
$program = "$classes\$progId"

if ($Unregister) {
    if (!$PSCmdlet.ShouldProcess($progId, 'Unregister current-user Open with handler')) { return }
    if ((Test-Path -LiteralPath $openWith) -and (Get-Item -LiteralPath $openWith).GetValueNames() -contains $progId) {
        Remove-ItemProperty -LiteralPath $openWith -Name $progId
    }
    foreach ($key in @("$program\shell\open\command", "$program\shell\open", "$program\shell", $program)) {
        if (Test-Path -LiteralPath $key) { Remove-Item -LiteralPath $key }
    }
} else {
    $editor = Get-Item -LiteralPath $EditorPath
    if ($editor.PSIsContainer -or $editor.Name -ne 'CSConfig.Wpf.exe') {
        throw 'Specify the installed CSConfig.Wpf.exe.'
    }
    $command = '"{0}" --open-file "%1"' -f $editor.FullName
    if (!$PSCmdlet.ShouldProcess($command, 'Register current-user .csconfig Open with handler')) { return }
    foreach ($key in @($program, "$program\shell\open\command", $openWith)) {
        if (!(Test-Path -LiteralPath $key)) { New-Item -Path $key -Force | Out-Null }
    }
    Set-Item -LiteralPath $program -Value 'CSConfig configuration'
    Set-Item -LiteralPath "$program\shell\open\command" -Value $command
    New-ItemProperty -LiteralPath $openWith -Name $progId -Value ([byte[]]@()) -PropertyType None -Force | Out-Null
}

if (-not ('CSConfigShellNotification' -as [type])) {
    Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class CSConfigShellNotification {
    [DllImport("shell32.dll")]
    public static extern void SHChangeNotify(uint eventId, uint flags, IntPtr item1, IntPtr item2);
}
"@
}
[CSConfigShellNotification]::SHChangeNotify(0x08000000, 0, [IntPtr]::Zero, [IntPtr]::Zero)
