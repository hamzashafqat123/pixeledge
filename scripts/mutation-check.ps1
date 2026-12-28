# Breaks one rule at a time, in a temporary copy of the source, and checks that the tests notice.
# Usage: powershell -ExecutionPolicy Bypass -File scripts\mutation-check.ps1 [-From 1]
param([int]$From = 1)

$ErrorActionPreference = 'Stop'
$env:MSBUILDDISABLENODEREUSE = '1'
$root = Split-Path -Parent $PSScriptRoot
$work = Join-Path ([IO.Path]::GetTempPath()) "pixeledge-mutants-$PID"
$core = 'src\PixelEdge.Core'
$server = 'src\PixelEdge.Server'

# Unit and Process are filters: which tests should notice. Without them, that project is not run.
$mutants = @(
    @{ Name = 'No lock between processes'; File = "$core\VariantMaker.cs"; Unit = 'VariantMakerTests'; Process = 'OneRenderTests'
       Edits = @(, @('store.Locks.TryTake(flight.Variant.Stripe)', 'store.Locks.TryTake(Guid.NewGuid().ToString())')) }
    @{ Name = 'A lock counts as abandoned after a while'; File = "$core\VariantMaker.cs"; Unit = 'A_slow_holder'; Process = 'A_slow_renderer'
       Edits = @(, @('store.Locks.TryTake(flight.Variant.Stripe)', 'store.Locks.TryTake(pause < 80 ? StoreLocks.StripeName(flight.Variant.Stripe) : Guid.NewGuid().ToString())')) }
    @{ Name = 'No second look at the store under the lock'; File = "$core\VariantMaker.cs"; Unit = 'VariantMakerTests'; Process = 'OneRenderTests'
       Edits = @(, @('ours is null || store.Contains(flight.Variant)', 'ours is null')) }
    @{ Name = 'Requests in one process do not share their work'; File = "$core\VariantMaker.cs"; Unit = 'VariantMakerTests'
       Edits = @(@('started = !_flights.TryGetValue(variant, out var flight);', "Flight? flight = null;`n            started = true;"), @('_flights.Add(variant, flight);', '_flights[variant] = flight;')) }
    @{ Name = 'Written under the final name at once'; File = "$core\VariantStore.cs"; Process = 'CrashTests'
       Edits = @(@('var temporary = Path.Combine(_temporary, StoreLocks.StripeName(variant.Stripe));', "var temporary = PathOf(variant);`n        Directory.CreateDirectory(Path.GetDirectoryName(temporary)!);"),
                 @('await FileMoves.MoveAsync(temporary, path, overwrite: true, stop);', '')) }
    @{ Name = 'The length of a file is not checked'; File = "$core\VariantFile.cs"; Unit = 'StoreTests'
       Edits = @(, @('!= file.Length - HeaderBytes', '< 0')) }
    @{ Name = 'Files are removed while they are read'; File = "$core\VariantStore.cs"; Unit = 'StoreTests'; Process = 'SlowReaderTests'
       Edits = @(@('FileAccess.Read, FileShare.Read, bufferSize: 0', 'FileAccess.Read, FileShare.Read | FileShare.Delete, bufferSize: 0'),
                 @('using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, bufferSize: 1, FileOptions.DeleteOnClose);', 'File.Delete(path);')) }
    @{ Name = 'Files are removed under a held lock'; File = "$core\VariantStore.cs"; Unit = 'StoreTests'
       Edits = @(, @('if (render is null)', 'if (path.Length == 0)')) }
    @{ Name = 'The most recently used go first'; File = "$core\VariantStore.cs"; Unit = 'StoreTests'
       Edits = @(, @('files.OrderBy(', 'files.OrderByDescending(')) }
    @{ Name = 'The queue has no limit'; File = "$core\WorkGate.cs"; Unit = 'VariantMakerTests'; Process = 'A_full_queue'
       Edits = @(, @('_admitted >= slots + queue', '_admitted < 0')) }
    @{ Name = 'Renders at once have no limit'; File = "$core\WorkGate.cs"; Unit = 'VariantMakerTests'
       Edits = @(, @('await _slots.WaitAsync(stop);', 'await Task.Yield();')) }
    @{ Name = 'Work goes on for clients who have left the queue'; File = "$core\VariantMaker.cs"; Unit = 'VariantMakerTests'; Process = 'When_a_client_leaves'
       Edits = @(, @('--flight.Callers == 0 && !flight.Begun', '--flight.Callers < 0')) }
    @{ Name = 'A render has no time limit'; File = "$core\VariantMaker.cs"; Unit = 'A_render_that_takes_too_long'
       Edits = @(, @('codec.Render(original, variant, limit.Token)', 'codec.Render(original, variant, CancellationToken.None)')) }
    @{ Name = 'A failed render stays in the list'; File = "$core\VariantMaker.cs"; Unit = 'A_failure_reaches_all'
       Edits = @(, @("lock (_flights)`n            {`n                Forget(flight);`n            }", '')) }
    @{ Name = 'Images may be enlarged'; File = "$core\Variant.cs"; Unit = 'CanonicalFormTests'
       Edits = @(, @('return Math.Min(step, largest);', 'return step;')) }
    @{ Name = 'The parameters are not made canonical'; File = "$core\Variant.cs"; Unit = 'CanonicalFormTests'; Process = 'Equivalent_urls'
       Edits = @(, @('width = NextStep(facts.Width, step => step >= boxWidth || HeightInside(step, facts) >= boxHeight);', 'width = Math.Min(facts.Width, boxWidth ?? facts.Width);')) }
    @{ Name = 'An id is not checked'; File = "$core\OriginalStore.cs"; Process = 'Urls_that_are_not_signed'
       Edits = @(, @('if (!IsId(id))', 'if (id.Length == 0)')) }
    @{ Name = 'The size in the header is not checked'; File = "$server\VipsCodec.cs"; Unit = 'A_bomb'; Process = 'Bombs'
       Edits = @(, @('width > LargestSide || height > LargestSide || width * height > _maxPixels', 'width < 0')) }
    @{ Name = 'The EXIF orientation is ignored'; File = "$server\VipsCodec.cs"; Unit = 'The_exif_orientation'
       Edits = @(, @('outputProfile: hasProfile', 'noRotate: true, outputProfile: hasProfile')) }
    @{ Name = 'The colour profile is ignored'; File = "$server\VipsCodec.cs"; Unit = 'An_embedded_colour_profile'
       Edits = @(, @('hasProfile ? "srgb" : null', 'null')) }
    @{ Name = 'Metadata stays in a JPEG'; File = "$server\VipsCodec.cs"; Unit = 'The_exif_orientation'
       Edits = @(, @('interlace: false, keep: Enums.ForeignKeep.None', 'interlace: false, keep: Enums.ForeignKeep.All')) }
    @{ Name = 'Broken files are accepted at upload'; File = "$server\VipsCodec.cs"; Unit = 'A_file_that_was_cut_short'; Process = 'Bombs'
       Edits = @(, @('image.Avg();', '')) }
    @{ Name = 'The signature is not checked'; File = "$server\ImageEndpoints.cs"; Process = 'Urls_that_are_not_signed'
       Edits = @(, @('query[UrlSigner.Parameter] is not [{ } signature] || !signer.IsValid(id, parameters, signature)', 'signer is null')) }
    @{ Name = 'No Vary header'; File = "$server\ImageEndpoints.cs"; Process = 'HttpTests'
       Edits = @(, @('headers.Vary = HeaderNames.Accept;', '')) }
)

function Invoke-Tests([string]$project, [string]$filter) {
    $output = dotnet test (Join-Path $work "tests\$project") -c Release --no-build --nologo --filter $filter --logger 'console;verbosity=normal'
    if (-not ($output | Select-String -Quiet '^\s*(Total tests|Passed!|Failed!)')) { throw "No test ran in $project with the filter $filter." }
    $output | Select-String '^\s+Failed (\S+)' | ForEach-Object { ($_.Matches[0].Groups[1].Value -split '\.')[-1] } | Sort-Object -Unique
}

$missed = 0
New-Item -ItemType Directory -Force $work | Out-Null
try {
    Copy-Item (Join-Path $root 'Directory.Build.props'), (Join-Path $root '.editorconfig') $work
    foreach ($folder in 'src', 'tests') {
        robocopy (Join-Path $root $folder) (Join-Path $work $folder) /E /XD bin obj /NFL /NDL /NJH /NJS /NP | Out-Null
    }

    foreach ($mutant in $mutants | Select-Object -Skip ($From - 1)) {
        $path = Join-Path $work $mutant.File
        $original = [IO.File]::ReadAllText($path)
        $source = $original.Replace("`r`n", "`n")
        foreach ($edit in $mutant.Edits) {
            if (([regex]::Matches($source, [regex]::Escape($edit[0]))).Count -ne 1) {
                throw "Mutant '$($mutant.Name)' no longer matches exactly one place in $($mutant.File)."
            }

            $source = $source.Replace($edit[0], $edit[1])
        }

        [IO.File]::WriteAllText($path, $source)
        $mutant.Name
        foreach ($kind in 'Unit', 'Process') {
            if (-not $mutant[$kind]) { continue }
            $project = if ($kind -eq 'Unit') { 'PixelEdge.Tests' } else { 'PixelEdge.ProcessTests' }
            $build = dotnet build (Join-Path $work "tests\$project") -c Release -m:1 --nologo -v q -p:TreatWarningsAsErrors=false -p:EnforceCodeStyleInBuild=false -p:UseSharedCompilation=false
            if ($LASTEXITCODE -ne 0) { $build | Select-Object -Last 5; throw "Mutant '$($mutant.Name)' does not compile." }
            $failed = @(Invoke-Tests $project $mutant[$kind])
            if ($failed.Count -eq 0) { "    NOT CAUGHT by $project"; $missed++ }
            $failed | ForEach-Object { "    $($kind): $_" }
        }

        [IO.File]::WriteAllText($path, $original)
    }
}
finally {
    Remove-Item -Recurse -Force $work
}

"$($mutants.Count - $From + 1) mutants, $missed misses"
exit $missed
