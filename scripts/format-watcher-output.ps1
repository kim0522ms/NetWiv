# The watcher deliberately removes Main and writes malformed C# before recovery.
# Keep its diagnostics visible without triggering the compiler problem matcher.
process {
    if ($_ -match '[/\\](managed|aot) watcher[/\\]App\.csproj\]' -and
        $_ -match ': error (CS5001|CS1040|CS1002):') {
        $_ -replace ': error (CS5001|CS1040|CS1002):', ': expected watcher diagnostic $1:'
    } else {
        $_
    }
}
