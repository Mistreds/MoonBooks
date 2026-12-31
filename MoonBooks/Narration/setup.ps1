#requires -Version 7.0
param(
    [ValidateSet('both', 'speech', 'roles', 'none')][string]$Models = 'both',
    [string]$Runtime = $(if ($env:MOONBOOKS_VOICE_HOME) { $env:MOONBOOKS_VOICE_HOME } else { Join-Path $PSScriptRoot '../../artifacts/voice-runtime' })
)
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64') {throw 'Requires Windows x64.'}
$Runtime = [IO.Path]::GetFullPath($Runtime)
$env:UV_CACHE_DIR = Join-Path $Runtime 'uv-cache'
$env:UV_PYTHON_INSTALL_DIR = Join-Path $Runtime 'python'
$env:UV_PYTHON_BIN_DIR = Join-Path $Runtime 'tools'
$env:UV_HTTP_TIMEOUT = '180'
$env:UV_HTTP_RETRIES = '5'
$uv = Join-Path $Runtime 'bootstrap/bin/uv.exe'
$py = Join-Path $Runtime '.venv/Scripts/python.exe'
if (!(Test-Path -LiteralPath $uv)) {
    python -m pip install --disable-pip-version-check --target (Join-Path $Runtime 'bootstrap') 'uv==0.14.0'
    if ($LASTEXITCODE) {throw 'Failed to install uv.'}
}
if (!(Test-Path -LiteralPath $py)) {
    & $uv venv --managed-python --python 3.12 (Join-Path $Runtime '.venv')
    if ($LASTEXITCODE) {throw 'Failed to install Python 3.12.'}
}
& $uv pip install --python $py -r (Join-Path $PSScriptRoot 'requirements.txt')
if ($LASTEXITCODE) {throw 'Failed to install libraries.'}
# Use only the inference path. Denoiser, training and the Gradio demo are not used.
& $uv pip install --python $py --no-deps 'voxcpm==2.0.3'
if ($LASTEXITCODE) {throw 'Failed to install VoxCPM.'}
& $py -I -c "import importlib.metadata as m; assert m.version('torch') == '2.8.0+cu128' and m.version('torchaudio') == '2.8.0+cu128'" 2>$null
if ($LASTEXITCODE) {
    $wheel = Join-Path $Runtime 'torch-2.8.0+cu128-cp312-cp312-win_amd64.whl'
    $url = 'https://download-r2.pytorch.org/whl/cu128/torch-2.8.0%2Bcu128-cp312-cp312-win_amd64.whl'
    $hash = '0ad925202387f4e7314302a1b4f8860fa824357f9b1466d7992bf276370ebcff'
    for ($try = 1; $try -le 12; $try++) {
        if ((Test-Path -LiteralPath $wheel) -and (Get-FileHash -LiteralPath $wheel).Hash -eq $hash) {break}
        & curl.exe --fail --location --silent --show-error --connect-timeout 25 --speed-limit 1024 --speed-time 90 --continue-at - --output $wheel $url
        if (!$LASTEXITCODE) {break}
        Start-Sleep -Seconds 4
    }
    if ((Get-FileHash -LiteralPath $wheel).Hash -ne $hash) {throw 'Torch download incomplete or SHA-256 mismatch.'}
    & $uv pip install --python $py --index-url https://download.pytorch.org/whl/cu128 $wheel 'torchaudio==2.8.0+cu128'
    if ($LASTEXITCODE) {throw 'Failed to install Torch.'}
}
& $py -I -X utf8 -c "import torch, torchaudio, voxcpm, imageio_ffmpeg; from transformers import Qwen3ForCausalLM; print(torch.cuda.get_device_name()); print(imageio_ffmpeg.get_ffmpeg_exe())"
if ($LASTEXITCODE) {throw 'Check the NVIDIA driver and CUDA support.'}
if ($Models -ne 'none') {
    & (Join-Path $PSScriptRoot 'fetch-models.ps1') -Only $Models -Runtime $Runtime
}
