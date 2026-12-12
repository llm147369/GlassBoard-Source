$ErrorActionPreference = 'Stop'
$encG = [System.Text.Encoding]::GetEncoding(936)
$encU = [System.Text.Encoding]::UTF8
$encL = [System.Text.Encoding]::GetEncoding(28591)

$files = @(Get-ChildItem src\GlassBoard -Filter *.cs | ForEach-Object { $_.FullName })
$totalFixed = 0
foreach ($path in $files) {
  $bytes = [System.IO.File]::ReadAllBytes($path)
  $latin = $encL.GetString($bytes)
  $lines = $latin -split "`n"
  $fixed = 0
  for ($i = 0; $i -lt $lines.Count; $i++) {
    $lineBytes = $encL.GetBytes($lines[$i])
    $hasLow = $false
    foreach ($x in $lineBytes) { if ($x -ge 0x80 -and $x -le 0x9F) { $hasLow = $true; break } }
    if (-not $hasLow) { continue }
    $u = $encU.GetString($lineBytes)
    if ($u.Contains([char]0xFFFD)) { continue }
    $lines[$i] = $encL.GetString($encG.GetBytes($u))
    $fixed++
  }
  if ($fixed -gt 0) {
    $out = $encL.GetBytes(($lines -join "`n"))
    [System.IO.File]::WriteAllBytes($path, $out)
  }
  '{0}: fixed={1}' -f (Split-Path $path -Leaf), $fixed
  $totalFixed += $fixed
}
'totalFixed=' + $totalFixed