$ErrorActionPreference = 'Stop'
$encG = [System.Text.Encoding]::GetEncoding(936)
$encU = [System.Text.Encoding]::UTF8
$encL = [System.Text.Encoding]::GetEncoding(28591)

$files = @(Get-ChildItem src\GlassBoard -Filter *.cs | ForEach-Object { $_.FullName })

foreach ($path in $files) {
  $bytes = [System.IO.File]::ReadAllBytes($path)
  $latin = $encL.GetString($bytes)
  $lines = $latin -split "`n"
  $fixed = 0
  $kept = 0
  for ($i = 0; $i -lt $lines.Count; $i++) {
    $line = $lines[$i]
    $lineBytes = $encL.GetBytes($line)
    $g = $encG.GetString($lineBytes)
    $bad = ($g -match '[\u4e00-\u9fa5]\?|\?[\u4e00-\u9fa5]') -or ($g.Contains([char]0xFFFD))
    if (-not $bad) { continue }
    $u = $encU.GetString($lineBytes)
    $uClean = (-not $u.Contains([char]0xFFFD))
    if ($uClean) {
      $newBytes = $encG.GetBytes($u)
      $lines[$i] = $encL.GetString($newBytes)
      $fixed++
    } else {
      $kept++
    }
  }
  $out = $encL.GetBytes(($lines -join "`n"))
  [System.IO.File]::WriteAllBytes($path, $out)
  $verify = $encG.GetString([System.IO.File]::ReadAllBytes($path))
  $badAfter = ([regex]::Matches($verify, '[\u4e00-\u9fa5]\?|\?[\u4e00-\u9fa5]')).Count
  '{0}: fixed={1} kept={2} badAfter={3}' -f $path, $fixed, $kept, $badAfter
}
'done'