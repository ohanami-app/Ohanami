# 0055. 画像の特徴ベクトルは、DirectML で動かし、GPU の会社を問わない

状態: 採用

## 背景

画像の特徴ベクトルを作る SigLIP2(0011)は、これまで ONNX Runtime(以下 ORT。モデルを動かす Microsoft のライブラリ)の CUDA 実行プロバイダー(以下 CUDA EP)で動かしていた。CUDA EP は NVIDIA の GPU でしか動かない。使う人から見た問題は、たとえば次のとおり。

- Radeon の GPU を積んだ PC で Ohanami を入れる。GPU は VRAM に余裕があり、ゲームも動く。それでも、特徴ベクトル検索のインデックスが作れない。CUDA EP が使う NVIDIA のライブラリ(cuDNN など)が、その PC では動かないため。
- zip に NVIDIA の cuDNN(7 個で約 488MiB。0016)が入っている。使う人が、Ohanami とは別の会社の大きな DLL を、受け取る(0045)。

DirectML(DirectX 12 経由で、AMD・Intel・NVIDIA の GPU で機械学習を動かす Windows の仕組み)は、ORT の DirectML 実行プロバイダー(以下 DML EP)から使える。ただし、制約と代償がある。

- ORT の DirectML 版の NuGet パッケージ(`Microsoft.ML.OnnxRuntime.DirectML`)は、1.24.4 が最後の版である。ORT の公式の説明では、DirectML は保守だけが続く扱いで、新機能の開発は WinML(Windows の新しい機械学習の仕組み)に移っている。ORT の版を上げ続けることは、この選び方では期待できない。
- DML EP は、メモリパターンの最適化(`EnableMemoryPattern`)を切り、実行モードを逐次(`ORT_SEQUENTIAL`)にし、同じセッションで同時に Run を呼ばない前提で使う。扱える ONNX の opset(ONNX の演算の定義の版。新しいほど、新しい演算が使える)は 20 まで。
- DirectML 本体の DLL(`DirectML.dll`)は、ORT のパッケージには入らず、別のパッケージ(`Microsoft.AI.DirectML`)にある。Windows にも `DirectML.dll` が入っている(`System32`。版は Windows の更新で変わる)ので、アプリのフォルダに置き忘れても、エラーにならず、Windows のものが黙って読まれる。
- `DirectML.dll` の使用許諾条件の 2 項 a) は、使い方についての情報を、ソフトウェアが集めて Microsoft に送ることがある、と書いている。

## 決定

**画像側の特徴ベクトルは、ORT 1.24.4 の DirectML 版と DirectML 1.15.4 で動かす。** 動かすプロセスは 0056(画像の埋め込みの子プロセス)で決める。CUDA EP と cuDNN は使わない。テキスト側(CPU)・モデル・出力の形は変えない(0011)。

- **パッケージ**: `Microsoft.ML.OnnxRuntime.Gpu` 1.31.1 を外し、`Microsoft.ML.OnnxRuntime.DirectML` 1.24.4 と `Microsoft.AI.DirectML` 1.15.4 を足す。版は固定する。DirectML の NuGet は 1.24.4 が最後で、ここから上げる先が無い。
- **`DirectML.dll` を置く**: `Microsoft.AI.DirectML` の build 資産は、Core のような AnyCPU のプロジェクトでは、それを推移参照するプロジェクトの出力に DLL を置かない。そこで、`build/OhanamiDirectML.targets` が、NuGet のキャッシュ(`bin/x64-win/DirectML.dll`)から、`DirectML.dll` だけを、名前を指定して出力に置く。exe を作る App・Bench・Core.Tests が取り込む。無ければビルドを止める。pdb と `DirectML.Debug.dll` は置かない。
- **セッション**(`OrtSessions.OpenImageDml`): `EnableMemoryPattern=false`、`ORT_SEQUENTIAL`、`session.disable_cpu_ep_fallback=1`、`AppendExecutionProvider_DML(device_id)`。`device_id` は、使う GPU をアプリが選ぶ決まり(0054)の `GpuSelector.Inspect(GpuSelector.NoMinimum)` が返す `SelectedGpu.DxgiIndex`。`disable_cpu_ep_fallback` は、DML EP で扱えないノードが CPU に黙って落ちて遅くなるのを、例外で止めるために付ける。エンコーダは、1 本のワーカーから排他して Run を呼ぶ(同時に呼ばない制約と同じ向き)。
- **読まれた `DirectML.dll` を、起動の自己検査で確かめる**(`NativeSelfCheck`。0015 の自己検査の流れ): 読み込まれた `DirectML.dll` が、アプリのフォルダにあり、版が `ExpectedDirectMLVersion`(1.15.4)で始まること。外れたら、セッションを作らず止める。必須のファイル(事前検査)に `DirectML.dll` を加える。
- **置いた `DirectML.dll` の版も、セッションを作る前に確かめる**(`NativeRuntime.VerifyRequiredFiles`): アプリのフォルダの `DirectML.dll` の版が `ExpectedDirectMLVersion` と違う(読めない)なら、ORT を呼ばずに止める。Windows の `System32` の 1.15.6 を置くと、版の比較より前に、ORT のセッション初期化が HRESULT `80070715` の例外で落ち、その文は ORT の内部の文のままになるため。足りない DLL の止め方と同じく、文は利用者向け(zip を展開し直す)で、完全なパスはログにだけ書く。読み込まれたあとの比較は、置いた物と実際に読まれた物が同じことの確認として残す。
- **`runs.runtime_json` には、キーを足すだけ**にする(0006)。足すキーは次のとおり。既存のキーは消さない。値が変わるのは `settings`(CUDA のオプションの代わりに、DML のオプションとセッションの設定)と `execution_provider`(`DmlExecutionProvider`)。

| 足すキー | 中身 |
|---|---|
| `method` | `DirectML` |
| `ort_version` | 自己検査が読んだ ORT の版 |
| `directml` | `path`・`version`(読み込まれた `DirectML.dll`) |
| `gpu` | `name`・`luid`・`driver_version`・`dxgi_index`(選んだ GPU。選んだものが無ければ null) |

- **GPU を使えないときの文**: 「GPU を使えません」の文から、NVIDIA の名前を外す。形は、止める文の決まり(0047)のとおり「{使えないもの}を使えません。{すべきこと} ({細部})」。細部は、ORT・Windows が返した文をそのまま残す。
- **診断の出力**: DirectML も ETW の診断イベントを出す。止める手段は見つけておらず、止めずに README に書く(0053)。
- **残すもの(CUDA 側)**: VLM の `llama-server`(llama.cpp の CUDA 版)は、今も CUDA のランタイム(`cudart`・`cublas`・`cublasLt`)を使う。これらと、`llama-server` の置き場の設定(`OhanamiLlamaDir`)は、VLM の実行の仕組みを替えるときまで残す。外したのは、cuDNN と、ORT の CUDA 版の DLL だけ。

## 検討した案

| 案 | 採らなかった理由 |
|---|---|
| CUDA EP(ORT 1.31.1 の CUDA 版)のまま | NVIDIA の GPU でしか動かない。cuDNN(約 488MiB)の同梱が要り、NVIDIA の規約(0045)を配る側が負う |
| DirectML の既定の `device_id`(0)に任せる | 内蔵の GPU が 0 番になりうる(0054) |
| ORT を自前でビルドして、新しい版で DirectML を使う | ORT のビルドと配布の保守が増える。DML EP の保守の状態は、版を上げても変わらない |
| WinML に移る | 測っていない。今の DML EP で、速さも結果も足りている(根拠) |
| `DirectML.dll` を Windows のものに任せる(同梱しない) | 版が Windows の更新で変わる。結果の再現が、PC ごとに変わりうる。同梱を抜いても、エラーも警告も出ず、Windows のものが読まれる(根拠)ので、気づけない |
| 自己検査をしない(読まれた DLL の場所と版を確かめない) | 上と同じ。置き忘れに気づく手がかりが無い |
| 画像側を、ORT の CPU 実行にする | 1 枚が約 1.8 秒(根拠)で、1 万枚で約 5 時間かかる。GPU が使える PC では選ばない |

## 根拠

測ったのは、RTX 3070(VRAM 8GB)の PC と、内蔵の Radeon、Windows 標準の Basic Render Driver(WARP。GPU の無い PC の代わり)。モデルは SigLIP2(0011)で、画像は作った 30 枚と、乱数の種から作った入力。手元のデータ(私物の画像・DB)は使っていない。測った数字の元のファイルは公開していない。測定は、ORT をプロセスの中で動かして行った(子プロセスで動かす前。0056)。

次の表は、1 つのセッションで同じ 30 枚を繰り返して 1030 枚を続けて流したときの、速さとメモリ(0011 の線の測り方と同じ)。CUDA は ORT 1.31.1、DirectML は ORT 1.24.4。GPU は、ほかのプロセスに使われていない状態。

| 項目 | CUDA 1.31.1 | DirectML 1.24.4 | 0011 の線 |
|---|---|---|---|
| 1030 枚全体の Run の中央値 | 80.1 ms | 79.2 ms | |
| 最後の 100 枚の中央値(最初の 100 枚は CUDA 79.9 ms、DirectML 79.1 ms) | 80.4 ms | 78.9 ms | 落ちない |
| 専用 VRAM(100 枚目 → 1030 枚目。自プロセス) | 2215 → 2215 MiB | 1770 → 1770 MiB | 差は 100 MiB 以内 |
| 作業セット(100 枚目 → 1030 枚目) | +38 MiB | +31 MiB | 差は 100 MiB 以内 |
| 作成前 → 破棄後 1.5 秒の GPU 全体 | +154 MiB | −20 MiB | +600 MiB 以下 |
| 破棄後の自プロセスの専用 VRAM | 141 MiB | 0.02 MiB | |

- 1 万枚の処理は、1 枚約 79ms で、約 13 分(0011 の線は 1 時間以内)。
- DirectML は、破棄で専用 VRAM が全部戻る。CUDA は、CUDA コンテキストの約 140MiB が残っていた。
- 連続 5000 枚でも、Run の中央値は 75.7〜80.7 ms の範囲で、専用 VRAM は増えなかった。作業セットは 100 枚ごとに数 MiB ずつ増え、2500 枚あたりで平らになった。

次の表は、決まった入力に対する GPU の結果と、CPU の ORT の結果との違い(`1 − cos`。0 なら同じ向き)。入力は、固定の種で作った乱数 3 つ・滑らかな模様・ブロックの模様の 5 つ。

| 経路 | 1 − cos の最大 |
|---|---|
| CUDA 1.31.1(参考) | 2.5e-12 |
| RTX 3070 の DirectML 1.24.4 | 4.5e-12 |
| 内蔵 Radeon の DirectML | 1.1e-10 |
| WARP(DirectML) | 5.7e-12 |

- 作った 30 枚の画像での差は、内蔵 Radeon で最大 3e-9。GPU のテストの基準(1e-6。0011)には、2 桁以上の余裕がある。製品の経路(RTX 3070)での製品のコードのテストは、最大 3.5e-10 だった。TF32(NVIDIA の GPU が行列計算を速くするために、計算の精度を落とす数値の型)のように数値の型が変わる故障は、この基準で通らない。
- 同じ入力を 2 回 Run した結果は、どの経路でも一致した。NaN と無限大は無かった。
- GPU の無い PC の代わりの WARP は、動くが 1 枚が約 22 秒(1 万枚で約 62 時間)で、使えない。`device_id` では WARP を選べない(セッションが作れない)。
- 内蔵 Radeon は動くが、1 枚が約 2.1 秒。使う GPU を選ぶ決まり(0054)が、専用メモリの小さい GPU を外す。

`DirectML.dll` を出力から抜いた状態(Windows の 1.15.6 が読まれる)でも、エラーも警告も出ずに動き、結果は同梱の 1.15.4 と 1 ビットも違わなかった。1 枚は約 10% 遅かった(1 回きりの測定。ゆれの範囲かもしれない)。だから、同梱の漏れは、結果を見ても気づけない。読まれた `DirectML.dll` の場所と版を、自己検査で確かめる。確かめた実機では、ORT 1.24.4 と、アプリのフォルダの `DirectML.dll` 1.15.4 が読まれ、`cudnn*` は読まれなかった。

GPU のほかのアプリが VRAM を多く使っている状態(約 4.5GiB)で、同じテストを流した参考値は次のとおり。結果は同じ(`1 − cos` の最大 3.5e-10)だが、Run の中央値は 113 ms で、上の表より遅い。確保の一部が、VRAM が足りないために、専用ではなく共有メモリ(システムメモリ側)に回る。このとき、自プロセスの専用 VRAM は 237MiB、共有は 3205MiB で、合計は 3442MiB だった。専用の値だけを見ると、増えが小さく出る。GPU のテストは、専用と共有の合計で、作成後に増えたことと、破棄後に戻ったことを確かめる。

- 実測のうち、手元の空いた GPU での速さと VRAM は、RTX 3070 の 1 台のものである。ほかの GPU(Radeon の専用 GPU など)での速さは、測っていない(未確認)。
- GPU が空いていない状態の測り直しは、していない。

使う GPU の番号(`device_id`)の選ばれ方は、辞書を空にしても RTX 3070 が選ばれ、`minimum_power` を指定すると内蔵 Radeon が選ばれた。アプリは `device_id` を明示して渡す(0054)。

診断の記録については、0053 に測定がある。この ADR の関係は 2 点。

- `DirectML.dll` は、ORT とは別の名前の ETW のプロバイダー(`Microsoft.Windows.AI.MachineLearning.Dml`)を持つ。このプロバイダーは、Microsoft の診断データの収集に使う印(Microsoft Telemetry のグループ)を持つ。ORT の止める API では止まらず、止める手段は見つけていない。測った範囲では、GPU で動かす設定にした時点で、真偽値 1 つだけのイベントが 1 件出た。
- 使用許諾条件の 2 項 a) が書く「使い方の情報を集めて送る」が、この DLL で実際に何を送るかは、確かめていない(未確認)。`DirectML.dll` が通信の DLL(winhttp・wininet・ws2_32・wsock32・urlmon・webio)を、静的にも遅延読み込みでも読まないことは、`OrtTelemetryGuardTests` が確かめる。ただし、これは直接の通信が無いことを示すだけで、2 項 a) の中身の確認ではない。

## 結果

- 画像の特徴ベクトルが、GPU の会社を問わず、Windows の DirectML が使える GPU で作れる。zip から cuDNN(約 488MiB)と ORT の CUDA 版の DLL が減る。NVIDIA の規約を配る DLL は、`llama-server` が使う `cudart`・`cublas`・`cublasLt` だけになる(VLM の実行の仕組みを替えるまで)。
- 速さは CUDA と同じ(1 枚約 79ms)。専用 VRAM は約 2.2GiB から約 1.7GiB に減り、破棄で全部戻る。
- ORT の版は 1.24.4 で止まる。ORT の新しい版の機能・修正は、取り込めない。
- GPU に載らないノードが入ったモデルは、セッションが作れず止まる(`disable_cpu_ep_fallback`)。モデルを替えるときは、opset と、DML EP で扱える演算を確かめる。
- ビルドは、NuGet のキャッシュに `Microsoft.AI.DirectML` 1.15.4 があることを要る(`dotnet restore` で入る)。
- ほかの GPU のアプリが VRAM を多く使っていると、確保が共有メモリに回り、Run が遅くなる。

## 見直す合図

- DirectML の ORT の NuGet が、1.24.4 より新しい版で出る。または、WinML に、DML EP と同じ形(プロセス内、`device_id` で GPU を選ぶ)で動く道ができる。移行を比べる。
- 使う ORT の版を上げる必要が出る(モデルの演算が、1.24.4 の DML EP に無い、など)。自前のビルドか WinML を検討する。
- モデルを替える(0006)。opset と、DML EP で全ノードが動くことを、測り直す。
- 破棄後の VRAM が戻らなくなる、連続処理で増え続ける、速さが落ちる。ORT・DirectML の版や設定を見直す(別プロセスにすることは 0056 で決めた)。
- `DirectML.dll` の使用許諾条件の 2 項 a) が、実際に何を送るかが分かる。または、ETW を止める手段が見つかる(0053)。
- Radeon の専用 GPU や、Intel の GPU で、速さと結果を測る機会があったとき。
