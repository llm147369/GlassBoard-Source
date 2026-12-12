$ErrorActionPreference = 'Stop'

function Resolve-ConflictFile($path, $keepHead) {
  $bytes = [System.IO.File]::ReadAllBytes($path)
  # split on LF
  $text = [System.Text.Encoding]::ASCII.GetString($bytes)
  # work with raw text treating content as ASCII+high bytes passthrough via Latin1
  $latin = [System.Text.Encoding]::GetEncoding(28591)
  $s = $latin.GetString($bytes)
  $lines = [System.Collections.Generic.List[string]]@($s -split "`n")
  $out = New-Object System.Collections.Generic.List[string]
  $i = 0
  while ($i -lt $lines.Count) {
    $ln = $lines[$i]
    if ($ln.StartsWith('<<<<<<<')) {
      # collect ours (HEAD) until =======
      $head = New-Object System.Collections.Generic.List[string]
      $i++
      while ($i -lt $lines.Count -and -not $lines[$i].StartsWith('=======')) {
        $head.Add($lines[$i]); $i++
      }
      $i++  # skip =======
      $feat = New-Object System.Collections.Generic.List[string]
      while ($i -lt $lines.Count -and -not $lines[$i].StartsWith('>>>>>>>')) {
        $feat.Add($lines[$i]); $i++
      }
      $i++  # skip >>>>>>>
      if ($keepHead) { foreach ($h in $head) { $out.Add($h) } }
      else { foreach ($f in $feat) { $out.Add($f) } }
    } else {
      $out.Add($ln)
      $i++
    }
  }
  $joined = [string]::Join("`n", $out.ToArray())
  [System.IO.File]::WriteAllBytes($path, $latin.GetBytes($joined))
}

Resolve-ConflictFile 'src\GlassBoard\Controller.cs' $true
Resolve-ConflictFile 'src\GlassBoard\IslandHub.cs' $false
Write-Output 'conflicts resolved'
