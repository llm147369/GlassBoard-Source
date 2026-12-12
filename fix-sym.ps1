$ErrorActionPreference = 'Stop'
$path = 'src\GlassBoard\DockWindow.cs'
$bytes = [System.IO.File]::ReadAllBytes($path)
$encL = [System.Text.Encoding]::GetEncoding(28591)
$s = $encL.GetString($bytes)

# 2050: "?" => "设置"  →  "\u2699" => "设置"  (C9E8D6C3 = GBK 设置)
$old1 = '"?" => "' + $encL.GetString([byte[]](0xC9,0xE8,0xD6,0xC3)) + '"'
$new1 = '"\u2699" => "' + $encL.GetString([byte[]](0xC9,0xE8,0xD6,0xC3)) + '"'
# 2051: "?" => "应用"  →  "\u25A6" => "应用"  (D3A6D3C3 = GBK 应用)
$old2 = '"?" => "' + $encL.GetString([byte[]](0xD3,0xA6,0xD3,0xC3)) + '"'
$new2 = '"\u25A6" => "' + $encL.GetString([byte[]](0xD3,0xA6,0xD3,0xC3)) + '"'

$c1 = ([regex]::Matches($s, [regex]::Escape($old1))).Count
$c2 = ([regex]::Matches($s, [regex]::Escape($old2))).Count
if ($c1 -ne 1) { throw "old1 count=$c1" }
if ($c2 -ne 1) { throw "old2 count=$c2" }
$s = $s.Replace($old1, $new1).Replace($old2, $new2)
[System.IO.File]::WriteAllBytes($path, $encL.GetBytes($s))
'patched ok'