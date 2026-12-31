param(
    [ValidateSet('both', 'speech', 'roles')][string]$Only = 'both',
    [string]$Runtime = (Join-Path $PSScriptRoot '../../artifacts/voice-runtime')
)
$ErrorActionPreference = 'Stop'
function Get-MoonBooksWeights([string]$Repository, [string]$Revision, [string]$Name, [string[]]$Files) {
    $target = [IO.Path]::GetFullPath((Join-Path $Runtime "models/$Name"))
    [IO.Directory]::CreateDirectory($target) | Out-Null
    $info = Invoke-RestMethod "https://huggingface.co/api/models/$Repository/revision/${Revision}?blobs=true"
    if ($info.sha -ne $Revision) {throw "Unexpected revision for $Repository"}
    foreach ($filename in $Files) {
        $file = $info.siblings | Where-Object rfilename -eq $filename
        $path = Join-Path $target $filename
        if (!$file -or !$file.size) {throw "Missing file $filename"}
        if ((Test-Path -LiteralPath $path) -and (Get-Item -LiteralPath $path).Length -eq $file.size -and
            (!$file.lfs.sha256 -or (Get-FileHash -LiteralPath $path).Hash -eq $file.lfs.sha256)) {continue}
        Write-Host "Downloading $Name/$filename ($($file.size) bytes)"
        $url = "https://huggingface.co/$Repository/resolve/$Revision/$filename"
        $part = "$path.partial"
        for ($try = 1; $try -le 12; $try++) {
            if ((Test-Path -LiteralPath $part) -and (Get-Item -LiteralPath $part).Length -eq $file.size) {break}
            & curl.exe --fail --location --silent --show-error --connect-timeout 25 --speed-limit 1024 --speed-time 90 --continue-at - --output $part $url
            if ($LASTEXITCODE -eq 0) {break}
            Start-Sleep -Seconds 4
        }
        if ((Get-Item -LiteralPath $part).Length -ne $file.size) {throw "Incomplete download: $filename"}
        if ($file.lfs.sha256 -and (Get-FileHash -LiteralPath $part).Hash -ne $file.lfs.sha256) {throw "Checksum mismatch: $filename"}
        [IO.File]::Move($part, $path, $true)
    }
}
if ($Only -ne 'roles') {
    Get-MoonBooksWeights 'openbmb/VoxCPM2' '7936080b41163874f38610f46f438e2c0757f9fd' 'speech' @(
        'config.json','special_tokens_map.json','tokenizer_config.json','tokenizer.json',
        'audiovae.pth','model.safetensors'
    )
}
if ($Only -ne 'speech') {
    Get-MoonBooksWeights 'Qwen/Qwen3-4B-Instruct-2507' 'cdbee75f17c01a7cc42f958dc650907174af0554' 'roles' @(
        'config.json','generation_config.json','tokenizer_config.json','tokenizer.json','vocab.json','merges.txt',
        'model.safetensors.index.json','model-00001-of-00003.safetensors',
        'model-00002-of-00003.safetensors','model-00003-of-00003.safetensors','LICENSE'
    )
}
