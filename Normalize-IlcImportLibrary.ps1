param(
    [Parameter(Mandatory = $true)]
    [string] $SourcePath,
    [Parameter(Mandatory = $true)]
    [string] $DestinationPath
)

$ErrorActionPreference = 'Stop'
$ascii = [Text.Encoding]::ASCII
$archive = [IO.File]::ReadAllBytes($SourcePath)
$signature = "!<arch>" + [char]10
if ($archive.Length -lt 8 -or $ascii.GetString($archive, 0, 8) -cne $signature) {
    throw "Not a COFF archive: $SourcePath"
}

# MCG 1.7.6 parses the 12-byte archive timestamp as UInt32.
$replacement = $ascii.GetBytes('4294967295  ')
for ($offset = 8; $offset -lt $archive.Length; $offset = $nextOffset) {
    if ($archive.Length - $offset -lt 60 -or
        $archive[$offset + 58] -ne 0x60 -or $archive[$offset + 59] -ne 0x0A) {
        throw "Invalid COFF member header at offset ${offset}: $SourcePath"
    }

    $sizeText = $ascii.GetString($archive, $offset + 48, 10).Trim()
    $size = 0
    if (![int]::TryParse($sizeText, [ref] $size) -or $size -lt 0 -or
        $size -gt $archive.Length - $offset - 60) {
        throw "Invalid COFF member size at offset ${offset}: $SourcePath"
    }
    $nextOffset = $offset + 60 + $size + ($size % 2)
    if ($nextOffset -gt $archive.Length) {
        throw "Missing COFF member padding: $SourcePath"
    }

    if ($ascii.GetString($archive, $offset + 16, 12).Trim() -eq '-1') {
        [Array]::Copy($replacement, 0, $archive, $offset + 16, 12)
    }
}

$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($DestinationPath)
$temporary = "$destination.$([guid]::NewGuid().ToString('N')).tmp"
try {
    [IO.File]::WriteAllBytes($temporary, $archive)
    if ([IO.File]::Exists($destination)) {
        [IO.File]::Replace($temporary, $destination, [NullString]::Value)
    } else {
        [IO.File]::Move($temporary, $destination)
    }
} finally {
    [IO.File]::Delete($temporary)
}
