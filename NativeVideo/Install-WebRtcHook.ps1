param(
    [Parameter(Mandatory = $true)]
    [string] $WebRtcWindowsRoot
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $WebRtcWindowsRoot).ProviderPath
$dir = Join-Path $root 'third_party/winuwp_h264/H264Decoder'
$patch = Join-Path $PSScriptRoot 'WebRtcM71.patch'
$hook = 'GreenVitaRtpVideoHook.h'
$source = [IO.File]::ReadAllText((Join-Path $dir 'H264Decoder.cc'))
$installed = $source.Contains('#include "' + $hook + '"')
$gitArgs = @('-C', $root, 'apply', '--no-index')
if ($installed) {
    # Verify all hunks, including the class declaration, before refreshing the hook.
    & git @gitArgs --reverse --check $patch
    if ($LASTEXITCODE -ne 0) {
        throw 'Incomplete or older hook. Use clean WebRTC M71 decoder sources.'
    }
} else {
    & git @gitArgs --check $patch
    if ($LASTEXITCODE -ne 0) { throw 'Incompatible WebRTC M71 decoder sources.' }
    & git @gitArgs $patch
    if ($LASTEXITCODE -ne 0) { throw 'Failed to apply WebRTC M71 patch.' }
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot $hook) -Destination (Join-Path $dir $hook) -Force
