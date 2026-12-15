param(
    [Parameter(Mandatory = $true)]
    [string]$GameRoot,
    [string]$NativeSource
)

$ErrorActionPreference = 'Stop'
$gamePath = (Resolve-Path -LiteralPath $GameRoot).Path
if (-not $NativeSource) {
    $exportPath = Join-Path $gamePath 'export'
    if (-not (Test-Path -LiteralPath $exportPath)) {
        throw 'Supply -NativeSource with the path to your local Silverpine 1.7.3 DialogBox.cs export.'
    }
    $candidates = @(Get-ChildItem -LiteralPath $exportPath -Directory | ForEach-Object {
        $candidate = Join-Path $_.FullName 'Scripts\Assembly-CSharp\DialogBox.cs'
        if (Test-Path -LiteralPath $candidate -PathType Leaf) { Get-Item -LiteralPath $candidate }
    })
    if ($candidates.Count -ne 1) {
        throw 'Expected one local DialogBox.cs export. Select it explicitly with -NativeSource.'
    }
    $NativeSource = $candidates[0].FullName
}
$sourcePath = (Resolve-Path -LiteralPath $NativeSource).Path
$sourceText = [IO.File]::ReadAllText($sourcePath)
$start = $sourceText.IndexOf('public void DisplayText(string text,', [StringComparison]::Ordinal)
if ($start -lt 0) { throw 'Could not find the native DisplayText method.' }
$end = $sourceText.IndexOf('public async void SendInput()', $start, [StringComparison]::Ordinal)
if ($end -lt 0) { throw 'Could not find the end of the native AnimateText method.' }
$method = $sourceText.Substring($start, $end - $start).Trim()
$templatePath = Join-Path $PSScriptRoot 'Fixture\NativeCoroutine.cs.template'
$fixturePath = Join-Path $PSScriptRoot 'Fixture\NativeCoroutine.cs'
$template = [IO.File]::ReadAllText($templatePath)
$marker = '/* LOCAL_NATIVE_DIALOGUE */'
if ($template.IndexOf($marker, [StringComparison]::Ordinal) -lt 0) { throw 'Missing fixture insertion marker.' }
$generated = $template.Replace($marker, $method)
if (-not [IO.File]::Exists($fixturePath) -or [IO.File]::ReadAllText($fixturePath) -cne $generated) {
    [IO.File]::WriteAllText($fixturePath, $generated, [Text.UTF8Encoding]::new($false))
}

# Generated source and binaries stay local and must never be release assets.
& dotnet run --project (Join-Path $PSScriptRoot 'Tests.csproj') -c Release "-p:GameRoot=$gamePath" -- $gamePath $sourcePath
if ($LASTEXITCODE -ne 0) { throw "Regression checks failed (exit $LASTEXITCODE)." }
