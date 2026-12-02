param(
    [string]$ZigPath = '',
    [switch]$Test
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Invoke-Checked([string]$Program, [string[]]$Arguments) {
    & $Program @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Command failed ($LASTEXITCODE): $Program" }
}

function Find-VcVars64() {
    $vswhere = 'C:\Program Files (x86)\Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path -LiteralPath $vswhere) {
        $installs = & $vswhere -all -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
        foreach ($inst in $installs) {
            $bat = Join-Path $inst 'VC\Auxiliary\Build\vcvars64.bat'
            if (Test-Path -LiteralPath $bat) { return $bat }
        }
    }
    return $null
}

$root = $PSScriptRoot
$src = Join-Path $root 'src'
$tests = Join-Path $root 'tests'
$dist = Join-Path $root 'dist'
$single = Join-Path $dist 'single'
$build = Join-Path $root 'build'
$testOut = Join-Path $build 'tests'
$windows = [Environment]::GetFolderPath('Windows')
$csc = Join-Path $windows 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $csc)) { throw '64-bit .NET Framework C# compiler not found.' }
$gac = Join-Path $windows 'Microsoft.NET\assembly\GAC_MSIL'
$uiaRefs = @('UIAutomationClient','UIAutomationTypes','WindowsBase') | ForEach-Object {
    $path = Join-Path $gac "$_\v4.0_4.0.0.0__31bf3856ad364e35\$_.dll"
    if (-not (Test-Path -LiteralPath $path)) { throw "Missing .NET Framework assembly: $path" }
    '/reference:' + $path
}

$useZig = $false
$zig = $null
$vcvars = $null
if ($ZigPath) {
    $zig = (Get-Command $ZigPath -ErrorAction Stop).Source
    $useZig = $true
} else {
    $vcvars = Find-VcVars64
    if (-not $vcvars) {
        $zigCmd = Get-Command 'zig' -ErrorAction SilentlyContinue
        if ($zigCmd) { $zig = $zigCmd.Source; $useZig = $true }
        else { throw 'No C compiler found. Install Visual Studio C++ Build Tools (x64) or pass -ZigPath.' }
    }
}

function Compile-Native([string]$SourceFile, [string]$OutputFile, [switch]$Shared, [switch]$Optimize, [string[]]$Defines = @()) {
    if ($useZig) {
        $zigOpt = if ($Optimize) { '-O2' } else { '-O0' }
        $args = @('cc', '-target', 'x86_64-windows-gnu', $zigOpt)
        if ($Shared) { $args += '-shared' }
        foreach ($d in $Defines) { $args += ('-D' + $d) }
        $args += @($SourceFile, '-o', $OutputFile)
        Invoke-Checked $zig $args
    } else {
        $outDir = Split-Path -Parent $OutputFile
        $baseName = [IO.Path]::GetFileNameWithoutExtension($OutputFile)
        $objFile = Join-Path $outDir ($baseName + '.obj')
        $optFlag = if ($Optimize) { '/O2' } else { '/Od' }
        $kindFlag = if ($Shared) { '/LD' } else { '' }
        $defFlags = ($Defines | ForEach-Object { "/D$_" }) -join ' '
        $cmd = "call `"$vcvars`" >nul && cl /nologo /W3 $optFlag $kindFlag /MT /D_CRT_SECURE_NO_WARNINGS $defFlags `"/Fo$objFile`" `"/Fe$OutputFile`" `"$SourceFile`" kernel32.lib advapi32.lib /link /INCREMENTAL:NO"
        Invoke-Checked 'cmd.exe' @('/c', $cmd)
    }
}

New-Item -ItemType Directory -Force -Path $build, $single | Out-Null

Push-Location $build
try {
    $module = Join-Path $build 'ClockNativeV8.dll'
    $icon = Join-Path $build 'clock.ico'
    $iconTool = Join-Path $build 'generate_icon.exe'
    $cscCommon = @('/nologo','/codepage:65001','/platform:x64')

    Compile-Native -SourceFile (Join-Path $src 'clock_hook.c') -OutputFile $module -Shared -Optimize

    Invoke-Checked $csc ($cscCommon + @('/reference:System.Drawing.dll',
        ('/out:' + $iconTool), (Join-Path $root 'tools\GenerateIcon.cs')))
    Invoke-Checked $iconTool @($icon)

    $appSources = @(
        'NativeTaskbarClock.cs','TaskbarOverlay.cs','ClockSettings.cs','SettingsForm.cs',
        'TemplateEditor.cs','TemplateParts.cs','SettingsIpc.cs','StartupRetry.cs','Autostart.cs','ClockStorage.cs'
    ) | ForEach-Object { Join-Path $src $_ }

    $appArgs = $cscCommon + @('/target:winexe','/optimize+',
        ('/out:' + (Join-Path $single 'TimeZoneClock.exe')),
        '/reference:System.Windows.Forms.dll','/reference:System.Drawing.dll','/reference:System.Web.Extensions.dll',
        ('/win32icon:' + $icon), ('/resource:' + $module + ',ClockNativeV8.dll')) + $uiaRefs + $appSources
    Invoke-Checked $csc $appArgs
    Write-Host "Single-file build complete: $single"

    if ($Test) {
        New-Item -ItemType Directory -Force -Path $testOut | Out-Null

        Invoke-Checked $csc ($cscCommon + @(('/out:' + (Join-Path $testOut 'retry.exe')),
            (Join-Path $src 'StartupRetry.cs'), (Join-Path $tests 'startup_retry_test.cs')))
        Invoke-Checked $csc ($cscCommon + @(('/out:' + (Join-Path $testOut 'autostart.exe')),
            (Join-Path $src 'Autostart.cs'), (Join-Path $tests 'autostart_test.cs')))
        Invoke-Checked $csc ($cscCommon + @('/reference:System.Web.Extensions.dll', ('/out:' + (Join-Path $testOut 'settings.exe')),
            (Join-Path $src 'ClockSettings.cs'), (Join-Path $src 'TemplateParts.cs'), (Join-Path $tests 'settings_test.cs')))
        Invoke-Checked $csc ($cscCommon + @('/reference:System.Windows.Forms.dll','/reference:System.Drawing.dll',
            '/reference:System.Web.Extensions.dll', ('/out:' + (Join-Path $testOut 'settings_ui.exe')),
            (Join-Path $src 'ClockSettings.cs'), (Join-Path $src 'SettingsForm.cs'), (Join-Path $src 'TemplateEditor.cs'),
            (Join-Path $src 'TemplateParts.cs'), (Join-Path $tests 'settings_ui_test.cs')))
        Invoke-Checked $csc ($cscCommon + @(('/out:' + (Join-Path $testOut 'template_parts.exe')),
            (Join-Path $src 'TemplateParts.cs'), (Join-Path $tests 'template_parts_test.cs')))
        Invoke-Checked $csc ($cscCommon + @('/reference:System.Windows.Forms.dll','/reference:System.Drawing.dll',
            '/reference:System.Web.Extensions.dll', ('/out:' + (Join-Path $testOut 'template_editor.exe')),
            (Join-Path $src 'ClockSettings.cs'), (Join-Path $src 'TemplateParts.cs'), (Join-Path $src 'TemplateEditor.cs'),
            (Join-Path $tests 'template_editor_test.cs')))
        Invoke-Checked $csc ($cscCommon + @('/reference:System.Web.Extensions.dll', ('/out:' + (Join-Path $testOut 'storage.exe')),
            (Join-Path $src 'ClockSettings.cs'), (Join-Path $src 'TemplateParts.cs'), (Join-Path $src 'ClockStorage.cs'),
            (Join-Path $src 'Autostart.cs'), (Join-Path $tests 'storage_test.cs')))
        Invoke-Checked $csc ($cscCommon + @('/reference:System.Drawing.dll', ('/out:' + (Join-Path $testOut 'package.exe')),
            (Join-Path $tests 'package_test.cs')))
        Invoke-Checked $csc ($cscCommon + @('/reference:System.Windows.Forms.dll','/reference:System.Drawing.dll',
            ('/out:' + (Join-Path $testOut 'overlay.exe'))) + $uiaRefs + @((Join-Path $src 'TaskbarOverlay.cs'), (Join-Path $tests 'overlay_test.cs')))
        Invoke-Checked $csc ($cscCommon + @('/reference:System.Windows.Forms.dll','/reference:System.Drawing.dll',
            ('/out:' + (Join-Path $testOut 'overlay_text.exe'))) + $uiaRefs + @((Join-Path $src 'TaskbarOverlay.cs'), (Join-Path $tests 'overlay_text_test.cs')))
        Invoke-Checked $csc ($cscCommon + @(('/out:' + (Join-Path $testOut 'remote_test.exe')),
            (Join-Path $tests 'remote_test.cs')))

        $pipeSource = Join-Path $testOut 'SettingsIpc.test.cs'
        $pipeContent = [IO.File]::ReadAllText((Join-Path $src 'SettingsIpc.cs'))
        if (-not $pipeContent.Contains('"DualZoneClockV9_"')) { throw 'Cannot isolate the test pipe name.' }
        $pipeContent = $pipeContent.Replace('"DualZoneClockV9_"', ('"DualZoneClockV9Test' + [Guid]::NewGuid().ToString('N') + '_"'))
        [IO.File]::WriteAllText($pipeSource, $pipeContent, (New-Object Text.UTF8Encoding $false))
        Invoke-Checked $csc ($cscCommon + @('/reference:System.Windows.Forms.dll','/reference:System.Web.Extensions.dll',
            ('/out:' + (Join-Path $testOut 'ipc.exe')),
            (Join-Path $src 'ClockSettings.cs'), (Join-Path $src 'TemplateParts.cs'), $pipeSource, (Join-Path $tests 'ipc_test.cs')))

        $testDll = Join-Path $testOut 'clock_hook.test.dll'
        $testHookExe = Join-Path $testOut 'test_clock_hook.exe'
        $fixtureExe = Join-Path $testOut 'fixture_clock.exe'
        Compile-Native -SourceFile (Join-Path $src 'clock_hook.c') -OutputFile $testDll -Shared -Optimize -Defines @('CLOCK_TEST')
        Compile-Native -SourceFile (Join-Path $tests 'test_clock_hook.c') -OutputFile $testHookExe
        Compile-Native -SourceFile (Join-Path $tests 'fixture_clock.c') -OutputFile $fixtureExe

        Push-Location $testOut
        try {
            foreach ($name in @('retry.exe','autostart.exe','settings.exe','settings_ui.exe','template_parts.exe','template_editor.exe','storage.exe','ipc.exe','overlay.exe','overlay_text.exe','test_clock_hook.exe')) {
                Invoke-Checked (Join-Path $testOut $name) @()
            }
            Invoke-Checked (Join-Path $testOut 'package.exe') @((Join-Path $single 'TimeZoneClock.exe'))
            Invoke-Checked (Join-Path $testOut 'remote_test.exe') @($fixtureExe, $testDll, $module)
        } finally { Pop-Location }
        Write-Host 'All isolated tests passed.'
    }
} finally { Pop-Location }
