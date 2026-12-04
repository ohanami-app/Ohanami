<#
.SYNOPSIS
  ビルドとテストに要る、リポジトリに入れていないファイルを取って置く。手で動かす。ネットワークに出るのは、このスクリプトだけ(製品ではない)。

.DESCRIPTION
  取るもの(取得元は一次の配布元だけ):
    1. llama.cpp b12110 の Vulkan 版の zip(GitHub の ggml-org/llama.cpp のリリース)。
       製品が使うファイルだけを取り出して、<runtime>\llama.cpp\b12110-vulkan\ に置く(ADR 0057)。
    2. 通常のテストに要る tokenizer.json(timm/ViT-SO400M-16-SigLIP2-384 のコミット fec784da… の同名のファイル)。
       <models>\ViT-SO400M-16-SigLIP2-384__ohanami\textual\ に置く。
    3. Visual C++ ランタイムの 5 つの DLL(版 14.52.37029.0)。Microsoft の再配布パッケージ(VC_redist.x64.exe)を取って、中の cab から DLL を取り出し、
       <runtime>\vcruntime\14.52.37029_x64\ に置く(ADR 0044)。パッケージは実行しない。取り出しに使うのは、Windows の expand.exe だけ。
       取れない・取り出せない・SHA-256 が合わないときは、手で置く案内を出して、終了コード 1 で止まる(-SkipVc で省く)。

  確かめること(1 つでも違えば、その場で止まる。置いたファイルは、確かめたあとにだけ置く):
    - zip の SHA-256(このスクリプトの定数)。zip の中の、置くファイルごとの SHA-256(tools/release/allowed-files.tsv の値)。
    - tokenizer.json の SHA-256(定数。models/MANIFEST.tsv の値と同じことも確かめる)。
    - VC_redist.x64.exe の SHA-256(定数)。取り出した 5 つの DLL の SHA-256(tools/release/allowed-files.tsv の値)。
  置き場に、同じ名前で中身の違うファイルがあれば、止まる(-Force で上書きする)。全部そろっていれば、何も取らない。
  zip と VC_redist.x64.exe は、%TEMP%\ohanami-fetch に取り、成功したら消す(-KeepDownloads で残す。途中で止まったときは残るが、再開はしない。次は取り直す)。

  取る量: llama.cpp の zip 約 38MB、VC++ の再配布パッケージ 約 19MB(どちらも成功したら消す)。置く量は、runtime 約 0.1GB。作業の場所に、取った分と、VC++ の取り出しの途中の分(約 40MB)の空きが要る。

.PARAMETER RuntimeDirectory
  runtime/ に当たるフォルダ。既定は、環境変数 OHANAMI_RUNTIME_DIR、なければリポジトリの runtime/。

.PARAMETER ModelsDirectory
  models/ に当たるフォルダ。既定は、環境変数 OHANAMI_MODELS_DIR、なければリポジトリの models/。

.PARAMETER WorkDirectory
  zip と VC_redist.x64.exe を取る場所。既定は %TEMP%\ohanami-fetch。

.PARAMETER SkipRuntime
  llama.cpp を取らない。

.PARAMETER SkipTokenizer
  tokenizer.json を取らない。

.PARAMETER SkipVc
  VC++ ランタイムを取らない。

.PARAMETER KeepDownloads
  取った zip と VC_redist.x64.exe を消さない。

.PARAMETER Force
  置き場にある、中身の違うファイルを上書きする。

.EXAMPLE
  pwsh tools/runtime/Get-Runtime.ps1
#>
[CmdletBinding()]
param(
    [string]$RuntimeDirectory,
    [string]$ModelsDirectory,
    [string]$WorkDirectory = (Join-Path $env:TEMP 'ohanami-fetch'),
    [switch]$SkipRuntime,
    [switch]$SkipTokenizer,
    [switch]$SkipVc,
    [switch]$KeepDownloads,
    [switch]$Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
Add-Type -AssemblyName System.IO.Compression.FileSystem

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$runtimeDir = if ($RuntimeDirectory) { $RuntimeDirectory } elseif ($env:OHANAMI_RUNTIME_DIR) { $env:OHANAMI_RUNTIME_DIR } else { Join-Path $repoRoot 'runtime' }
$modelsDir = if ($ModelsDirectory) { $ModelsDirectory } elseif ($env:OHANAMI_MODELS_DIR) { $env:OHANAMI_MODELS_DIR } else { Join-Path $repoRoot 'models' }
$runtimeDir = [System.IO.Path]::GetFullPath($runtimeDir)
$modelsDir = [System.IO.Path]::GetFullPath($modelsDir)
$workDir = [System.IO.Path]::GetFullPath($WorkDirectory)
$stageDir = Join-Path $workDir 'stage'

# ---- 取得元(一次の配布元だけ)。置き場の名前は build/*.targets と同じ(DistributionLayoutTests が突き合わせる)
$llamaBase = 'https://github.com/ggml-org/llama.cpp/releases/download/b12110'
$sets = @(
    @{
        Name = 'llama.cpp b12110 (Vulkan 版)'
        Url = "$llamaBase/llama-b12110-bin-win-vulkan-x64.zip"
        Sha256 = '9732a5e48887ca54d0bfe4af4324dc85fd56cd8cda19b52df3542fa6ebe6874f'
        Dest = 'llama.cpp\b12110-vulkan'
        Label = 'llama.cpp'
        EntryDir = ''
    }
)
$tokenizer = @{
    Url = 'https://huggingface.co/timm/ViT-SO400M-16-SigLIP2-384/resolve/fec784dabb3081a5f101fc74eefaf9d1ed08237b/tokenizer.json'
    Sha256 = '220c63d496e0c14e63eb656c91e0215e926202e4c74b1f089e09f1920d779b04'
    Dest = 'ViT-SO400M-16-SigLIP2-384__ohanami\textual\tokenizer.json'
}
# VC++ の再配布パッケージ。URL は、公式の恒久リンク(https の短縮)が解決した先で、途中の 64 桁は、パッケージの SHA-256(大文字)。
# 取得元が差し替わっても、Sha256 が違えば止まる。許可の表の VC++ の 5 行(SHA-256)は、このパッケージの中の DLL の値。
$vcRedist = @{
    Name = 'VC++ 再配布パッケージ 14.52.37029.0 (x64)'
    Url = 'https://download.visualstudio.microsoft.com/download/pr/78d061c5-9ef3-42ab-98ed-3309d1095dc4/9C02C9ED120F671B900E6B9471D890E3B2414117A7E53F4AE2E855466FA2B7C9/VC_redist.x64.exe'
    Sha256 = '9c02c9ed120f671b900e6b9471d890e3b2414117a7e53f4ae2e855466fa2b7c9'
}
$vcDest = 'vcruntime\14.52.37029_x64'
$vcLabelPrefix = 'vc++'

# ---- 許可の表(tools/release/allowed-files.tsv)。置いたファイルの SHA-256 の正解
$tablePath = Join-Path $PSScriptRoot '..\release\allowed-files.tsv'
$tableLines = [System.IO.File]::ReadAllLines($tablePath, [System.Text.Encoding]::UTF8)
if ($tableLines.Count -lt 2 -or $tableLines[0] -ne "path`tsha256`tsource") { throw "許可の表の 1 行目が「path<TAB>sha256<TAB>source」でない: $tablePath" }
$table = [System.Collections.Generic.List[object]]::new()
foreach ($line in $tableLines | Select-Object -Skip 1) {
    if ($line.Length -eq 0) { continue }
    $c = $line.Split("`t")
    if ($c.Count -ne 3) { throw "許可の表の列数が 3 でない: $line" }
    $table.Add([pscustomobject]@{ Name = $c[0]; Sha256 = $c[1]; Label = $c[2] })
}

function Get-Expected([string]$label, [switch]$Prefix) {
    $rows = @($table | Where-Object { if ($Prefix) { $_.Label.StartsWith($label, [System.StringComparison]::Ordinal) } else { $_.Label -ceq $label } })
    if ($rows.Count -eq 0) { throw "許可の表に、出どころ「$label」の行が無い" }
    foreach ($r in $rows) {
        if ($r.Name -notmatch '^[A-Za-z0-9._-]+$') { throw "許可の表のファイル名が、平らな名前でない: $($r.Name)" }
        if ($r.Sha256 -notmatch '^[0-9a-f]{64}$') { throw "許可の表の SHA-256 が、小文字 16 進 64 桁でない: $($r.Name)" }
    }
    return $rows
}

function Get-Sha256([string]$path) { (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant() }

function Save-Download([string]$url, [string]$sha256, [string]$path) {
    # 取り済みで、SHA-256 が合えば使う。違えば、消して取り直す(途中からの再開はしない)
    if (Test-Path -LiteralPath $path) {
        if ((Get-Sha256 $path) -eq $sha256) { Write-Host "   取り済み: $path"; return }
        Remove-Item -LiteralPath $path -Force
    }
    if (-not (Get-Command curl.exe -ErrorAction SilentlyContinue)) { throw 'curl.exe が無い(Windows 10 以降に入っている)。' }
    Write-Host "   取る: $url"
    New-Item -ItemType Directory -Path (Split-Path $path) -Force | Out-Null
    & curl.exe --fail --location --silent --show-error --retry 3 --output $path $url
    if ($LASTEXITCODE -ne 0) { throw "取得に失敗した(curl の終了コード $LASTEXITCODE): $url" }
    # 取った直後(中身を開く前)の照合。VC++ のパッケージも、ここを通る。定数と違えば、取ったファイルを消して止まる
    # (GetRuntimeScriptTests が、この文言があることを読む)
    $got = Get-Sha256 $path
    if ($got -ne $sha256) {
        Remove-Item -LiteralPath $path -Force
        throw "取ったファイルの SHA-256 が定数と違う: $url`n  定数 $sha256`n  実際 $got`n(取得元が差し替わった、または回線で壊れた。取ったファイルは消した)"
    }
    Write-Host "   SHA-256 一致: $sha256"
}

function Get-DestState([string]$dir, $files) {
    # 置き場の状態: ok(全部あって一致)/ missing(足りない)/ differs(同じ名前で中身が違う物がある)
    $missing = $false
    foreach ($f in $files) {
        $p = Join-Path $dir $f.Name
        if (-not (Test-Path -LiteralPath $p)) { $missing = $true; continue }
        if ((Get-Sha256 $p) -ne $f.Sha256) { return @{ State = 'differs'; File = $f.Name } }
    }
    return @{ State = $(if ($missing) { 'missing' } else { 'ok' }); File = $null }
}

function Install-Files([string]$stage, [string]$dir, $files) {
    New-Item -ItemType Directory -Path $dir -Force | Out-Null
    foreach ($f in $files) {
        $dst = Join-Path $dir $f.Name
        Copy-Item -LiteralPath (Join-Path $stage $f.Name) -Destination "$dst.part" -Force
        Move-Item -LiteralPath "$dst.part" -Destination $dst -Force
    }
}

function Save-LargestCab([string]$exe, [string]$cabPath) {
    # パッケージ(WiX Burn の exe)の中にある cab(先頭 4 バイトが MSCF)のうち、いちばん大きいものを、そのまま切り出す。
    # 画面用の小さい cab と、中身(DLL)を持つ大きい cab が入っている。大きい cab は、この版(14.52.37029.0)では 1 つ
    $bytes = [System.IO.File]::ReadAllBytes($exe)
    $bestOffset = -1
    $bestSize = [long]0
    $pos = 0
    while ($pos -lt $bytes.Length -and ($i = [Array]::IndexOf($bytes, [byte]0x4D, $pos)) -ge 0) {
        $pos = $i + 1
        # MSCF の署名、cab の版(1.3)、ヘッダの大きさ、ファイルの中に収まる大きさ、を満たすものだけを数える
        if ($i + 36 -gt $bytes.Length -or $bytes[$i + 1] -ne 0x53 -or $bytes[$i + 2] -ne 0x43 -or $bytes[$i + 3] -ne 0x46) { continue }
        if ($bytes[$i + 24] -ne 3 -or $bytes[$i + 25] -ne 1) { continue }
        $size = [long][BitConverter]::ToUInt32($bytes, $i + 8)
        if ($size -lt 36 -or $i + $size -gt $bytes.Length) { continue }
        if ($size -gt $bestSize) { $bestOffset = $i; $bestSize = $size }
    }
    if ($bestOffset -lt 0) { throw "パッケージの中に、cab が見つからない: $exe" }
    New-Item -ItemType Directory -Path (Split-Path $cabPath) -Force | Out-Null
    $fs = [System.IO.File]::Create($cabPath)
    try { $fs.Write($bytes, $bestOffset, [int]$bestSize) } finally { $fs.Dispose() }
    Write-Host "   パッケージの中の cab: 位置 $bestOffset、$bestSize バイト"
}

function Expand-Cab([string]$cab, [string]$dest) {
    # Windows に入っている expand.exe だけで開く(追加の道具は使わない)
    $expand = Join-Path $env:SystemRoot 'System32\expand.exe'
    if (-not (Test-Path -LiteralPath $expand)) { throw "expand.exe が無い(Windows に入っている): $expand" }
    New-Item -ItemType Directory -Path $dest -Force | Out-Null
    $out = & $expand '-F:*' $cab $dest 2>&1
    if ($LASTEXITCODE -ne 0) { throw "expand.exe が失敗した(終了コード $LASTEXITCODE): $cab`n$($out -join "`n")" }
}

$placed = [System.Collections.Generic.List[string]]::new()
$sourceNotes = @{}   # 置き場ごとの SOURCE.txt の行

if (Test-Path -LiteralPath $stageDir) { Remove-Item -LiteralPath $stageDir -Recurse -Force }
New-Item -ItemType Directory -Path $stageDir -Force | Out-Null

# ---- 1. llama.cpp
if (-not $SkipRuntime) {
    Write-Host "== 1. llama.cpp を $runtimeDir に置く"
    foreach ($set in $sets) {
        $files = Get-Expected $set.Label
        $dir = Join-Path $runtimeDir $set.Dest
        $state = Get-DestState $dir $files
        if ($state.State -eq 'differs' -and -not $Force) {
            throw "置き場に、中身の違うファイルがある: $(Join-Path $dir $state.File)(上書きするなら -Force)"
        }
        $note = "$($set.Name)`n  取得元: $($set.Url)`n  zip の SHA-256: $($set.Sha256)`n  置いたファイル: $($files.Count) 個(SHA-256 は tools/release/allowed-files.tsv と同じ)"
        if (-not $sourceNotes.ContainsKey($set.Dest)) { $sourceNotes[$set.Dest] = [System.Collections.Generic.List[string]]::new() }
        $sourceNotes[$set.Dest].Add($note)
        if ($state.State -eq 'ok') { Write-Host "   $($set.Name): 置き済み($($files.Count) 個。取らない)"; continue }

        Write-Host "   $($set.Name)"
        $zipPath = Join-Path $workDir ([System.IO.Path]::GetFileName($set.Url))
        Save-Download $set.Url $set.Sha256 $zipPath

        $stage = Join-Path $stageDir ($set.Dest -replace '[\\/]', '_')
        New-Item -ItemType Directory -Path $stage -Force | Out-Null
        $zip = [System.IO.Compression.ZipFile]::OpenRead($zipPath)
        try {
            foreach ($f in $files) {
                # 取り出す名前は、表のファイル名で決める(zip の中の名前では、置き場所を決めない)
                $entry = $zip.GetEntry($set.EntryDir + $f.Name)
                if ($null -eq $entry) { throw "zip に、置くファイルが無い: $($set.EntryDir)$($f.Name)($($set.Url))" }
                $target = Join-Path $stage $f.Name
                [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $target, $true)
                $got = Get-Sha256 $target
                if ($got -ne $f.Sha256) { throw "取り出したファイルの SHA-256 が、許可の表と違う: $($f.Name)`n  表 $($f.Sha256)`n  実際 $got" }
            }
        }
        finally { $zip.Dispose() }
        Install-Files $stage $dir $files
        foreach ($f in $files) { $placed.Add((Join-Path $dir $f.Name)) }
        Write-Host "   置いた: $dir($($files.Count) 個。SHA-256 は表と一致)"
        if (-not $KeepDownloads) { Remove-Item -LiteralPath $zipPath -Force }
    }
    foreach ($dest in $sourceNotes.Keys) {
        $text = "このフォルダのファイルは、tools/runtime/Get-Runtime.ps1 が取って置いた。製品が使うファイルだけを、zip から取り出してある。`n`n" + ($sourceNotes[$dest] -join "`n`n") + "`n"
        [System.IO.File]::WriteAllText((Join-Path (Join-Path $runtimeDir $dest) 'SOURCE.txt'), $text, (New-Object System.Text.UTF8Encoding($false)))
    }
}

# ---- 2. tokenizer.json
if (-not $SkipTokenizer) {
    Write-Host "== 2. tokenizer.json を $modelsDir に置く"
    # 定数が、Git に入っている models/MANIFEST.tsv の値と同じことを確かめる(食い違えば、テストが落ちるので、ここで止める)
    $manifestPath = Join-Path $repoRoot 'models\MANIFEST.tsv'
    $manifestRow = [System.IO.File]::ReadAllLines($manifestPath, [System.Text.Encoding]::UTF8) |
        Where-Object { $_.Split("`t").Count -ge 5 -and $_.Split("`t")[0] -like '*ViT-SO400M-16-SigLIP2-384__ohanami' -and $_.Split("`t")[2] -eq 'textual/tokenizer.json' } | Select-Object -First 1
    if (-not $manifestRow) { throw "models/MANIFEST.tsv に、textual/tokenizer.json の行が無い" }
    if ($manifestRow.Split("`t")[4] -ne $tokenizer.Sha256) { throw "tokenizer.json の SHA-256(定数)が、models/MANIFEST.tsv と違う: $($manifestRow.Split("`t")[4])" }

    $dest = Join-Path $modelsDir $tokenizer.Dest
    $isOk = $false
    if (Test-Path -LiteralPath $dest) {
        if ((Get-Sha256 $dest) -eq $tokenizer.Sha256) { $isOk = $true }
        elseif (-not $Force) { throw "置き場に、中身の違うファイルがある: $dest(上書きするなら -Force)" }
    }
    if ($isOk) { Write-Host "   置き済み: $dest(取らない)" }
    else {
        $path = Join-Path $workDir 'tokenizer.json'
        Save-Download $tokenizer.Url $tokenizer.Sha256 $path
        New-Item -ItemType Directory -Path (Split-Path $dest) -Force | Out-Null
        Copy-Item -LiteralPath $path -Destination "$dest.part" -Force
        Move-Item -LiteralPath "$dest.part" -Destination $dest -Force
        $placed.Add($dest)
        Write-Host "   置いた: $dest"
        if (-not $KeepDownloads) { Remove-Item -LiteralPath $path -Force }
    }
}

# ---- 3. VC++ ランタイム(再配布パッケージを取って、cab から取り出す。パッケージは実行しない)
$vcProblem = $null
if (-not $SkipVc) {
    Write-Host "== 3. VC++ ランタイムを $runtimeDir に置く"
    $files = Get-Expected $vcLabelPrefix -Prefix
    $dir = Join-Path $runtimeDir $vcDest
    $state = Get-DestState $dir $files
    if ($state.State -eq 'differs' -and -not $Force) { throw "置き場に、中身の違うファイルがある: $(Join-Path $dir $state.File)(上書きするなら -Force)" }
    if ($state.State -eq 'ok') { Write-Host "   置き済み: $dir($($files.Count) 個。取らない)" }
    else {
        $vcFailure = $null
        $exePath = Join-Path $workDir ([System.IO.Path]::GetFileName($vcRedist.Url))
        try {
            Write-Host "   $($vcRedist.Name)"
            Save-Download $vcRedist.Url $vcRedist.Sha256 $exePath

            # 取り出しは、この版のパッケージの作りだけに合わせてある(一般化しない)。合わなければ止まる:
            #   いちばん大きい cab → expand.exe → a4(x64 の CRT の cab) → expand.exe → 表の名前に _amd64 が付いたファイル
            $vcWork = Join-Path $stageDir 'vc-extract'
            $payloadCab = Join-Path $vcWork 'payload.cab'
            Save-LargestCab $exePath $payloadCab
            $payloadDir = Join-Path $vcWork 'payload'
            Expand-Cab $payloadCab $payloadDir
            $a4 = Join-Path $payloadDir 'a4'
            if (-not (Test-Path -LiteralPath $a4)) { throw "cab の中に、a4(x64 の CRT)が無い。パッケージの作りが、この版(14.52.37029.0)と違う" }
            $crtDir = Join-Path $vcWork 'crt'
            Expand-Cab $a4 $crtDir

            $stage = Join-Path $stageDir 'vc'
            New-Item -ItemType Directory -Path $stage -Force | Out-Null
            foreach ($f in $files) {
                $src = Join-Path $crtDir "$($f.Name)_amd64"
                if (-not (Test-Path -LiteralPath $src)) { throw "a4 の中に、置くファイルが無い: $($f.Name)_amd64" }
                $target = Join-Path $stage $f.Name
                Copy-Item -LiteralPath $src -Destination $target
                # 本当の番人は、この突き合わせである。expand.exe の終了コードは当てにならない(cab の中の、置く 5 つに関わらない所が壊れていても 0 を返す。
                # 置く 5 つの中身が壊れていても 0 を返すことがあり、その壊れは、ここでしか見つからない)。この照合を消すと、壊れた DLL が置かれる
                # (GetRuntimeScriptTests が、この文言があることを読む)
                $got = Get-Sha256 $target
                if ($got -ne $f.Sha256) { throw "取り出したファイルの SHA-256 が、許可の表と違う: $($f.Name)`n  表 $($f.Sha256)`n  実際 $got" }
            }
            Install-Files $stage $dir $files
            foreach ($f in $files) { $placed.Add((Join-Path $dir $f.Name)) }
            $text = "Visual C++ ランタイム(x64)のうち、ORT と llama-server が使う 5 つ。VC++ の再配布パッケージの中の DLL を、変更せずに取り出した(パッケージは実行していない)。`n取得元: $($vcRedist.Url)`nパッケージの SHA-256: $($vcRedist.Sha256)`nSHA-256 は tools/release/allowed-files.tsv と同じ(tools/runtime/Get-Runtime.ps1 が確かめた)。再配布の根拠: docs/adr/0044-vc-runtime-bundled-app-local.md`n"
            [System.IO.File]::WriteAllText((Join-Path $dir 'SOURCE.txt'), $text, (New-Object System.Text.UTF8Encoding($false)))
            Write-Host "   置いた: $dir($($files.Count) 個。SHA-256 は表と一致)"
        }
        catch { $vcFailure = $_.Exception.Message }
        if (-not $KeepDownloads -and (Test-Path -LiteralPath $exePath)) { Remove-Item -LiteralPath $exePath -Force }

        if ($vcFailure) {
            $vcProblem = @"
VC++ ランタイムの 5 つの DLL($(($files | ForEach-Object { $_.Name }) -join '、'))を、置けなかった。
理由: $vcFailure
取り方: 取得元が無くなった・取り出しの作りが合わない、などのときは、手で、その 5 つの DLL を $dir に置く。
  - 5 つは、Microsoft の VC++ 再配布パッケージ(x64)の、版 14.52.37029.0 の物。SHA-256 は tools/release/allowed-files.tsv の値と同じにする。ビルドは、5 つがあれば通る。
    配布物を作る(tools/release/Publish-Release.ps1)ときは、表と同じ SHA-256 でないと、突き合わせが失敗する。
  - 取得元: $($vcRedist.Url)(パッケージの SHA-256 は $($vcRedist.Sha256))。
  - 版と選び方の理由は、docs/adr/0044-vc-runtime-bundled-app-local.md。
"@
        }
    }
}

if (Test-Path -LiteralPath $stageDir) { Remove-Item -LiteralPath $stageDir -Recurse -Force }
if (-not $KeepDownloads -and (Test-Path -LiteralPath $workDir) -and -not (Get-ChildItem -LiteralPath $workDir -Force | Measure-Object).Count) { Remove-Item -LiteralPath $workDir -Force }

Write-Host "== 完了: 置いたファイル $($placed.Count) 個"
if ($vcProblem) {
    Write-Host $vcProblem -ForegroundColor Red
    exit 1
}
