$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
try {
    # Git prints harmless CRLF notices to stderr. Under Stop, Windows PowerShell
    # 5.1 would abort on them; judge the command by its exit code instead.
    $previousPreference = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { & git diff --check 2>$null; $checkExit = $LASTEXITCODE }
    finally { $ErrorActionPreference = $previousPreference }
    if ($checkExit -ne 0) { throw 'Whitespace check failed.' }

    # Include native code, build definitions and executable test/tool sources.
    $scanRoots = @((Join-Path $root 'src'), (Join-Path $root 'worker'),
        (Join-Path $root 'scripts'), (Join-Path $root 'tools'), (Join-Path $root 'tests'))
    $sources = @(Get-ChildItem -Path $scanRoots -Recurse -File -Include `
        *.cs, *.csproj, *.c, *.cc, *.cpp, *.cxx, *.h, *.hh, *.hpp, *.inl, *.cmake,
        *.py, *.xaml, *.ps1, *.iss, *.isl, *.json, *.props, *.targets, *.config, *.txt |
        Where-Object { $_.FullName -notmatch '[\\/](obj|bin)[\\/]' -and
            $_.FullName -ne $PSCommandPath })  # the rule file quotes the forbidden words itself
    $sources += @(Get-Item -LiteralPath (Join-Path $root 'Directory.Build.props'))

    $forbidden = 'WriteProcessMemory|CreateRemoteThread|SetWindowsHookEx|VirtualAllocEx|\bCreateProcessA\b|sk-fish-[A-Za-z0-9_-]{12,}|Bearer\s+[A-Za-z0-9_-]{24,}'
    $findings = @($sources | Select-String -Pattern $forbidden |
        Select-Object -ExpandProperty Path -Unique)
    if ($findings) {
        $names = $findings | ForEach-Object { Split-Path -Leaf $_ }
        throw ('Review the flagged source paths: ' + ($names -join ', '))
    }

    # 1.4.7 regression guards: a fresh install must never seed a factory API
    # service or a preset voice, upgraded settings must always pass through both
    # migrations, and adding a service must re-bind orphaned voices.
    $library = Join-Path $root 'src\VoiceBridge.App\MainWindow.Library.cs'
    $settings = Join-Path $root 'src\VoiceBridge.App\LocalSettings.cs'
    $main = Join-Path $root 'src\VoiceBridge.App\MainWindow.xaml.cs'
    $libraryText = [IO.File]::ReadAllText($library)
    $settingsText = [IO.File]::ReadAllText($settings)
    $mainText = [IO.File]::ReadAllText($main)
    if ($libraryText -match 'providers\.Insert\s*\(' -or
        $libraryText -match 'SyncDefaultFish|DefaultFishId|默认 Fish 连接') {
        throw 'A factory API service is being seeded again; fresh installs must start with an empty list.'
    }
    if ($libraryText -match 'VoicePresets|此前使用的音色|LegacyPresetProviderId' -or
        $mainText -match 'VoicePresets|此前使用的音色') {
        throw 'Factory preset voices must not be seeded any more; the library starts empty.'
    }
    if ($settingsText -notmatch 'ProviderMigration\.RemoveFactoryDefault') {
        throw 'LocalSettings.Load() must run the factory-default migration on upgraded settings.'
    }
    if ($settingsText -notmatch 'VoiceLibraryMigration\.RemoveFactoryVoices' -or
        $libraryText -notmatch 'VoiceLibraryMigration\.BindOrphanVoices') {
        throw 'Preset-voice migration and orphan-voice binding must stay wired up.'
    }
    $strayIds = @($sources | Where-Object { $_.FullName -match '\\src\\' } |
        Select-String -Pattern 'fish-default' |
        Select-Object -ExpandProperty Path -Unique |
        Where-Object { (Split-Path -Leaf $_) -ne 'ProviderMigration.cs' })
    if ($strayIds.Count -gt 0) {
        throw ('The factory id must only live in ProviderMigration.cs, found in: ' +
            (($strayIds | ForEach-Object { Split-Path -Leaf $_ }) -join ', '))
    }

    # These two test files hold a frozen excerpt and a synthetic API stub for its equivalence checks.
    $fixtures = @((Join-Path $root 'tests\wx-multi\slice\audited_wechat_keys.py'),
        (Join-Path $root 'tests\wx-multi\test_audited_wechat_keys.py'))
    $readers = @($sources | Where-Object { $_.FullName -notin $fixtures } | Select-String -Pattern 'ReadProcessMemory' |
        Select-Object -ExpandProperty Path -Unique)
    if ($readers.Count -ne 1 -or $readers[0] -ne (Join-Path $root 'worker\audited_wechat_keys.py')) {
        throw 'ReadProcessMemory must remain scoped to the audited worker excerpt.'
    }
    Write-Output 'Static boundary and obvious-secret scan: PASS'
}
finally { Pop-Location }
