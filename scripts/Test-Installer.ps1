#Requires -Version 7.0
[CmdletBinding()]
param([switch]$IncludeDesktopShortcut, [switch]$RequireSigned)

$ErrorActionPreference = 'Stop'
if (-not $IsWindows -or -not [Environment]::Is64BitProcess) {
    throw 'Run the installer test with 64-bit PowerShell on Windows.'
}

$projectRoot = Split-Path -Parent $PSScriptRoot
$recipe = Get-Content -Raw -LiteralPath (Join-Path $projectRoot 'Installer.iss')
$appNameMatch = [regex]::Match($recipe, '(?m)^#define AppName "([^"]+)"')
$appIdMatch = [regex]::Match($recipe, '(?m)^AppId=\{\{([0-9a-fA-F-]+)\}')
if (-not $appNameMatch.Success -or -not $appIdMatch.Success -or
    $recipe -notmatch '(?m)^PrivilegesRequired=lowest\r?$') {
    throw 'Expected an identified per-user Inno Setup package.'
}

$appName = $appNameMatch.Groups[1].Value
$uninstallSubkey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{' + $appIdMatch.Groups[1].Value + '}_is1'
$userRegistration = "HKCU:\$uninstallSubkey"
$machineRegistration = "HKLM:\$uninstallSubkey"
$startMenuLink = Join-Path ([Environment]::GetFolderPath('Programs', 'DoNotVerify')) "$appName.lnk"
$desktopLink = Join-Path ([Environment]::GetFolderPath('DesktopDirectory', 'DoNotVerify')) "$appName.lnk"
$startupLink = Join-Path ([Environment]::GetFolderPath('Startup', 'DoNotVerify')) "$appName.lnk"

foreach ($path in @($userRegistration, $machineRegistration, $startMenuLink, $desktopLink, $startupLink)) {
    if (Test-Path -LiteralPath $path) {
        throw "Installer test requires a profile without an existing app registration or shortcut: $path"
    }
}
$appMutexMatch = [regex]::Match($recipe, '(?m)^AppMutex=([^\r\n]+)')
$runningApp = $null
if ($appMutexMatch.Success -and [Threading.Mutex]::TryOpenExisting($appMutexMatch.Groups[1].Value.Trim(), [ref]$runningApp)) {
    $runningApp.Dispose()
    throw 'Exit the existing app before running the disposable installer test.'
}

$setupPath = Join-Path $projectRoot 'release\WindowDock-Setup-win-x64.exe'
$publishDirectory = Join-Path $projectRoot 'publish'
$noticeDirectory = Join-Path $projectRoot 'ThirdParty\dotnet'
$expectedFiles = @{}
foreach ($extension in @('.exe', '.dll', '.deps.json', '.runtimeconfig.json')) {
    $name = "$appName$extension"
    $expectedFiles[$name] = (Get-FileHash -LiteralPath (Join-Path $publishDirectory $name)).Hash
}
$expectedFiles['LICENSE'] = (Get-FileHash -LiteralPath (Join-Path $projectRoot 'LICENSE')).Hash
$notices = @(Get-ChildItem -LiteralPath $noticeDirectory -Filter '*.txt' -File)
if ($notices.Count -lt 2) { throw 'The .NET license and notice files are required.' }
foreach ($notice in $notices) {
    $expectedFiles[(Join-Path 'ThirdParty\dotnet' $notice.Name)] = (Get-FileHash -LiteralPath $notice.FullName).Hash
}

$setupInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo($setupPath)
$appInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $publishDirectory "$appName.exe"))
if ($setupInfo.ProductName.TrimEnd() -cne $appName -or
    $setupInfo.FileVersion.TrimEnd() -cne $appInfo.FileVersion.TrimEnd()) {
    throw 'Installer product name or version does not match the published application.'
}

$tempRoot = if ($env:RUNNER_TEMP) { $env:RUNNER_TEMP } else { [IO.Path]::GetTempPath() }
$testDirectory = Join-Path (Resolve-Path -LiteralPath $tempRoot).Path ('WindowDock-InstallerTest-' + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $testDirectory
$installDirectory = Join-Path $testDirectory 'Installed'
$installedExe = Join-Path $installDirectory "$appName.exe"
$uninstallerPath = Join-Path $installDirectory 'unins000.exe'
$installLog = Join-Path $testDirectory 'install.log'
$uninstallLog = Join-Path $testDirectory 'uninstall.log'
Write-Host "Installer test logs: $testDirectory"

function Assert-SignedFile {
    param([string]$Path)
    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    if ($signature.Status -ne 'Valid' -or $signature.SignatureType -ne 'Authenticode' -or
        $null -eq $signature.TimeStamperCertificate) {
        throw "Expected a trusted, timestamped Authenticode signature on '$Path'. Status: $($signature.Status)."
    }
}

function Assert-AsInvokerManifest {
    $sdkBins = Join-Path ([Environment]::GetEnvironmentVariable('ProgramFiles(x86)')) 'Windows Kits\10\bin'
    $manifestTool = Get-ChildItem -LiteralPath $sdkBins -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -match '^\d+\.\d+\.\d+\.\d+$' } |
        Sort-Object { [version]$_.Name } -Descending |
        ForEach-Object { Join-Path $_.FullName 'x64\mt.exe' } |
        Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } |
        Select-Object -First 1
    if (-not $manifestTool) {
        Write-Host 'Windows SDK manifest tool unavailable. Install mode will be verified from the log and HKCU.'
        return
    }

    $manifestPath = Join-Path $testDirectory 'setup.manifest'
    & $manifestTool '-nologo' "-inputresource:$setupPath;#1" "-out:$manifestPath"
    if ($LASTEXITCODE -ne 0 -or
        (Get-Content -Raw -LiteralPath $manifestPath) -notmatch 'requestedExecutionLevel[^>]+level="asInvoker"') {
        throw 'Expected an asInvoker installer manifest.'
    }
}

function Invoke-SetupProcess {
    param([string]$Executable, [string[]]$Arguments)
    $process = Start-Process -FilePath $Executable -ArgumentList $Arguments -WindowStyle Hidden -PassThru
    try {
        if (-not $process.WaitForExit(45000)) {
            $process.Kill($true)
            $null = $process.WaitForExit(5000)
            throw "Installer command timed out: $Executable"
        }
        if ($process.ExitCode -ne 0) { throw "Installer command returned $($process.ExitCode): $Executable" }
    } finally {
        $process.Dispose()
    }
}

function Assert-UninstallerTarget {
    if (Test-Path -LiteralPath $userRegistration) {
        $command = Get-ItemPropertyValue -LiteralPath $userRegistration -Name 'UninstallString'
        $expectedTarget = [regex]::Escape($uninstallerPath)
        if ($command -notmatch ('^(?:' + $expectedTarget + '|"' + $expectedTarget + '")(?:\s|$)')) {
            throw 'The uninstall registration does not refer to the staged uninstaller.'
        }
    }
}

# Read the Unicode shortcut fields on Windows with any system locale.
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

public static class InstallerShortcut
{
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int capacity, IntPtr findData, uint flags);
        void GetIDList(out IntPtr list);
        void SetIDList(IntPtr list);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder description, int capacity);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string description);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int capacity);
    }

    public static string[] Read(string path)
    {
        var shellLinkId = new Guid("00021401-0000-0000-C000-000000000046");
        var item = Activator.CreateInstance(Type.GetTypeFromCLSID(shellLinkId));
        try
        {
            ((IPersistFile)item).Load(path, 0);
            var link = (IShellLinkW)item;
            var target = new StringBuilder(260);
            var directory = new StringBuilder(260);
            link.GetPath(target, target.Capacity, IntPtr.Zero, 0);
            link.GetWorkingDirectory(directory, directory.Capacity);
            return new[] { target.ToString(), directory.ToString() };
        }
        finally
        {
            Marshal.FinalReleaseComObject(item);
        }
    }
}
'@

if ($RequireSigned) { Assert-SignedFile $setupPath }
Assert-AsInvokerManifest
$silentArguments = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART')
$setupArguments = $silentArguments + @('/NOCANCEL', ('/DIR="' + $installDirectory + '"'), ('/LOG="' + $installLog + '"'))
if ($IncludeDesktopShortcut) { $setupArguments += '/TASKS=desktopicon' }

try {
    try {
        Invoke-SetupProcess $setupPath $setupArguments
        if (-not (Select-String -LiteralPath $installLog -SimpleMatch 'Administrative install mode: No' -Quiet) -or
            (Test-Path -LiteralPath $machineRegistration)) {
            throw 'Installer did not use non-administrative mode.'
        }

        $registration = Get-ItemProperty -LiteralPath $userRegistration
        $expectedVersion = $setupInfo.FileVersion.TrimEnd()
        $expectedDisplayName = "$appName 버전 $expectedVersion"
        if ($registration.DisplayName -cne $expectedDisplayName -or
            $registration.DisplayVersion -cne $expectedVersion -or
            ([IO.Path]::TrimEndingDirectorySeparator($registration.InstallLocation) -ine $installDirectory)) {
            throw "Unexpected app registration: '$($registration.DisplayName)', '$($registration.DisplayVersion)', '$($registration.InstallLocation)'."
        }
        Assert-UninstallerTarget

        foreach ($relativePath in $expectedFiles.Keys) {
            $actualHash = (Get-FileHash -LiteralPath (Join-Path $installDirectory $relativePath)).Hash
            if ($actualHash -cne $expectedFiles[$relativePath]) { throw "Installed hash mismatch: $relativePath" }
        }
        $allowedFiles = @($expectedFiles.Keys) + @('unins000.exe', 'unins000.dat', 'unins000.msg')
        $unexpectedFiles = @(Get-ChildItem -LiteralPath $installDirectory -File -Recurse | Where-Object {
            $_.FullName.Substring($installDirectory.Length + 1) -notin $allowedFiles
        })
        if ($unexpectedFiles.Count) { throw "Unexpected installed files: $($unexpectedFiles.Name -join ', ')" }

        $links = @($startMenuLink)
        if ($IncludeDesktopShortcut) { $links += $desktopLink }
        elseif (Test-Path -LiteralPath $desktopLink) { throw 'Created a desktop shortcut without opt-in.' }
        foreach ($link in $links) {
            if (-not (Test-Path -LiteralPath $link -PathType Leaf)) { throw "Missing shortcut: $link" }
            $target, $workingDirectory = [InstallerShortcut]::Read($link)
            if ($target -ine $installedExe -or [IO.Path]::TrimEndingDirectorySeparator($workingDirectory) -ine $installDirectory) {
                throw "Unexpected shortcut target '$target' or working directory '$workingDirectory'. Expected '$installedExe' and '$installDirectory'."
            }
        }
        if (-not (Test-Path -LiteralPath $uninstallerPath -PathType Leaf)) { throw 'Staged uninstaller is missing.' }
        if ($RequireSigned) {
            Assert-SignedFile $installedExe
            Assert-SignedFile (Join-Path $installDirectory "$appName.dll")
            Assert-SignedFile $uninstallerPath
        }
        if (Test-Path -LiteralPath $startupLink) { throw 'Installer enabled login startup without opt-in.' }
        if ($env:GITHUB_ACTIONS -eq 'true') {
            $null = [IO.Directory]::CreateDirectory((Split-Path -Parent $startupLink))
            [IO.File]::Copy($startMenuLink, $startupLink)
        }
        Write-Host 'Per-user installation, payload hashes, and shortcuts verified.'
    } finally {
        if (Test-Path -LiteralPath $uninstallerPath -PathType Leaf) {
            Assert-UninstallerTarget
            $uninstaller = Get-Item -LiteralPath $uninstallerPath
            $installedFolder = Get-Item -LiteralPath $installDirectory
            if (($uninstaller.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                ($installedFolder.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw 'Refusing to launch an uninstaller through a reparse point.'
            }
            Invoke-SetupProcess $uninstaller.FullName ($silentArguments + ('/LOG="' + $uninstallLog + '"'))
        }
        $paths = @($installDirectory, $userRegistration, $machineRegistration, $startMenuLink, $desktopLink, $startupLink)
        # Inno's second uninstall phase may still be deleting the launcher.
        $deadline = [DateTime]::UtcNow.AddSeconds(8)
        do {
            $remaining = @($paths | Where-Object { Test-Path -LiteralPath $_ })
            if (-not $remaining.Count) { break }
            Start-Sleep -Milliseconds 100
        } while ([DateTime]::UtcNow -lt $deadline)
        if ($remaining.Count) { throw "Uninstall left test files or registration: $($remaining -join ', ')" }
    }
} catch {
    foreach ($log in @($installLog, $uninstallLog)) {
        if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log -Tail 40 | Write-Host }
    }
    throw
}
Write-Host 'Uninstall removed the staged installation, registration, and shortcuts.'
