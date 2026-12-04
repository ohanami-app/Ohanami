# 0053. 部品が出す診断の出力は、止められる物を止め、止められない物は README に書く

状態: 採用

## 背景

Ohanami は、画像・検索語・インデックスが PC の外に出ないことを約束している(README の「約束」)。この約束は、Ohanami のコードが何を送るかについてのもので、同梱している部品(ライブラリや DLL)が自分で出す記録は、別に確かめる必要がある。使う人から見た問題は、たとえば次のとおり。

- ファイアウォールのログを見て、Ohanami がどこにも接続していないことを確かめた。それでも、「部品が、Windows の仕組みを通して、PC の使用状況を誰かに渡していないか」は、ファイアウォールのログには出ない。
- 診断の記録に、使っている GPU の名前やドライバの版が含まれていると知った。画像の中身ではないが、約束の文を読んだ人が期待する範囲に入るのか、分からない。

画像の特徴ベクトルを計算する ONNX Runtime(以下 ORT。モデルを動かす Microsoft のライブラリ)の公式ビルドは、診断のイベントを、ETW(Event Tracing for Windows。プログラムが記録(イベント)を出し、受け手のセッションが受け取る、Windows の仕組み)に出す。ORT の NuGet パッケージの `Privacy.md` は、Windows の診断データの収集(Windows 側の判断で、同意の設定に従って Microsoft へ送られうる)と、1DS(Microsoft の、HTTPS で直接送る収集の部品)の 2 通りを書いている。

同梱する部品が変わると、止められる物も変わる。たとえば、ORT の DirectML 版が使う DirectML(Windows の GPU 推論の部品)の DLL(`DirectML.dll`)は、ORT とは別の名前の ETW のプロバイダー(`Microsoft.Windows.AI.MachineLearning.Dml`)を持つ(0055)。そのため、部品ごとに「止められるか」を調べて、結果を同じ場所に残す必要がある。

## 決定

**部品が出す診断の出力は、止める API があれば、アプリの中で止める。止められない物は、止められないと README の「約束」の節に書く。** 約束の文は変えない。

出力の元ごとの扱いは、次の表に 1 行ずつ足す。

| 出力の元 | 出る先 | 扱い | 止められない所 |
|---|---|---|---|
| ORT(`onnxruntime.dll`) | ETW | 止める。環境を作った直後と、セッションを作るたびに `DisableTelemetryEvents` を呼ぶ(`OrtSessions.EnsureEnv`) | 環境を作る瞬間に出る 4 種のイベントと、セッションを作ったあとの Run の途中で ETW のセッションが始まったときの再開 |
| DirectML(`DirectML.dll`) | ETW(プロバイダー名 `Microsoft.Windows.AI.MachineLearning.Dml`) | ORT の `DisableTelemetryEvents` は ORT のプロバイダーの旗を切るだけで、これには効かなかった(実測は「根拠」)。止める手段は、見つけていない。止めずに、README に書く | 測った範囲では、GPU で動かす設定にした時点の `ProcessInfo` 1 件(中身は真偽値 1 つ)。ほかの出力は見えなかった |

ORT の部分は、次のとおり。

- ORT の環境とセッションは、`OrtSessions`(`src/Ohanami.Core/Embedding/OrtSessions.cs`)だけが作る。`EnsureEnv` が、環境を返すたびに `DisableTelemetryEvents` を呼ぶ。セッションのオプションを作る口(`NewOptions`)は、必ず `EnsureEnv` を通るので、セッションを作るたびに止め直す。ORT の 1.24.4 のソースでは、この呼びは内部の旗を false にするだけで、状態も費用も増えない。
- 同梱の ORT のネイティブ DLL(`onnxruntime*.dll`)と `DirectML.dll` が、ネットワークの DLL(winhttp・wininet・ws2_32・wsock32・urlmon・webio)を、静的なインポートにも、遅延読み込み(使うときに読む形)のインポートにも持たないことを、テストで見張る(`OrtTelemetryGuardTests`)。
- ORT の環境・オプション・セッションを、止める呼びを通らずに作れる書き方がないことも、同じテストが、製品のソースを読んで見張る。ORT の名前空間を使ってよいファイルの一覧を決め、一覧にないファイルが使い始めたら落とす。`OrtSessions.cs` の外では、環境とオプションの型(`OrtEnv`・`SessionOptions`・`Ort*ProviderOptions`)と、セッションを作る書き方(型の名前を書かない `new(...)` と、`SessionOptions.Make…` のような静的な作り方を含む)を禁じる。
- 止める呼びが例外になったときは、握りつぶさず、セッションの作成も例外で止まる。1.24.4 のソースでは、この呼びは旗を書くだけで、失敗の道は見えない。

止められない ORT の 4 種(環境を作る瞬間に出る `ProcessInfo`・`RegisterEpLibraryStart`・`RegisterEpLibraryEnd`・`DriverInfo`)の中身は、全部 README に書く。測った範囲では、次のとおり(根拠の「何が出るか」の表)。

- `ProcessInfo`: ORT の版、デバッガーが付いているか、公式ビルドか、フレームワークの名前、動いている Windows のサービスの名前(測ったときは空)。同梱している 1.24.4 には、CPU の名前・論理プロセッサの数・メモリの量(MB)は無かった(1.31.1 には付く)。
- `DriverInfo`: PC にある表示アダプターの全部(単体 GPU と内蔵 GPU の両方)の名前と、ドライバの版。
- `RegisterEpLibraryStart`・`RegisterEpLibraryEnd`: 実行プロバイダーのライブラリの名前。
- DirectML の `ProcessInfo`(ORT の `ProcessInfo` とは別のプロバイダーが出す): GPU で動かす設定にした時点で 1 件。中身は真偽値 1 つ(測ったときは `true`)。

**調べた範囲**。調べた部品は ORT と DirectML だけ。llama.cpp(`llama-server.exe`)、CUDA のランタイム(llama.cpp の同梱物)、SkiaSharp、SQLite など、ほかの同梱の部品が診断の記録を出すかどうかは、調べていない(未確認)。調べたら、上の表に行を足す。

## 検討した案

| 案 | 採らなかった理由 |
|---|---|
| 何もしない | 既定のまま、セッションの作成・推論・破棄のたびにイベントが出る。ETW の受け手(Windows の診断データを集める仕組みなど)がいれば、受け取られる |
| 環境を作る前に止める | ORT の止める API は、環境(`OrtEnv`)のメソッドで、環境ができたあとにしか呼べない。環境変数や設定ファイルで先に止める手は、ETW の出力には無い(`Privacy.md` が挙げる止め方は、ビルド時の `--no_telemetry`、1DS だけに効く環境変数、実行時の API。1.24.4 の `telemetry.cc`(全 785 行)に、環境変数やレジストリを読む所は無かった) |
| ORT を自前でビルドする(`build.py --no_telemetry`) | 環境を作る瞬間のイベントも出なくなる。ただし、ORT のビルドと配布の保守が増える。今は、止められない範囲が小さく、出る内容も限られている(根拠)ので、採らない |
| Windows 側の設定で、ORT の記録の受け手を止める | 利用者の PC の設定を、アプリが書き換えることになる。しない |
| 環境変数 `ORT_DISABLE_TELEMETRY=1` を設定する | `Privacy.md`(1.31.1)は、1DS の収集に効くと書き、ETW(TraceLogging)の出力には使わないと書く。同梱の DLL に 1DS が入っている形跡は、今は無い(根拠)。入ったときに足す(見直す合図) |

## 根拠

測ったのは、手元の PC(Windows 11 Pro 10.0.26300。管理者ではなく、`Performance Log Users` のメンバー)で、ORT 1.24.4(DirectML 版のパッケージ。今の製品が同梱している版)と ORT 1.31.1(CUDA 版のパッケージ。以前の製品が同梱していた版。今は同梱していない)の `onnxruntime.dll`。入力は、手で作った、1 つの float を返すだけの合成のモデルで、CPU の実行(GPU は使わない)。子プロセスが、環境を作る → セッションを作る → 推論 3 回 → セッションの破棄、の順に動き、各段に印を付ける。その間、ORT の ETW のプロバイダー(GUID `{3A26B1FF-7484-7484-7484-15261F42614D}`。1.24.4 のソースの `telemetry.cc` にある)に、`logman` でユーザーモードのセッションを開いて、`tracerpt` で読んだ。手元のデータ(画像・DB)は使っていない。測った PC のイベントの中身(CPU・GPU の名前など)は、この ADR に書かない。実際のモデル(SigLIP2)での出力は測っていない。測定の数字の元のファイルは公開していない。DirectML 版(GPU を使う実行)の測定は、このあとの「DirectML での測定」にある。

**何が出るか**(止めないとき)。1 回の実行で、1.24.4 は 20 件、1.31.1 は 21 件。

| 段 | イベント | 中身(今回見えた範囲) |
|---|---|---|
| 環境を作る(止められない) | ProcessInfo | ORT の版・デバッガーが付いているか・公式ビルドか・フレームワークの名前・サービスの名前(空)。1.31.1 は CPU の名前・論理プロセッサの数・メモリの量(MB)も |
| | RegisterEpLibraryStart・RegisterEpLibraryEnd | 実行プロバイダーのライブラリの名前 |
| | DriverInfo | 表示アダプターの全部(単体と内蔵)の名前とドライバの版 |
| セッションを作る | ModelLoadStart/End・SessionCreationStart/End・ProviderOptions・SessionCreation(1.31.1 は EpDeviceUsage も) | モデルのファイル名・グラフの名前・演算の定義の領域と版・プロバイダーのオプション |
| 推論・破棄 | EvaluationStart/Stop・RuntimePerf(1.31.1 は EpDeviceUsage も) | 回数・時間 |

画像の中身や検索語が出ている形跡は、この測定では無かった。

**止める API が、いつから効くか**(受け取ったイベントの件数)。

| 呼ぶ時期 | 1.24.4 | 1.31.1 |
|---|---|---|
| 呼ばない | 20 | 21 |
| 環境を作った直後 | 6 | 4 |
| セッションを作った直後 | 12 | 測っていない |
| 環境を作った直後に呼び、そのあと(セッションを作る前)に ETW のセッションを始める | 14(セッション以降の全部が出た) | 測っていない |
| 上の続きで、ETW のセッションを始めたあと、セッションを作る前にもう一度呼ぶ | 0 | 測っていない |
| 環境を作った直後に呼び、セッションを作って 1 回 Run したあとに ETW のセッションを始める(もう呼ばない) | 5(EvaluationStart/Stop が 2 組と、破棄のときの RuntimePerf) | 測っていない |

- 環境を作った直後に呼んでも、環境を作る瞬間の 4 種(1.24.4 は DirectML の登録も含めて 6 件)は、呼ぶより前に出ているので止まらない。止まるのは、そのあとのイベント。
- あとから始めた ETW のセッションには、止めたはずのイベントが出る。ORT のソース(1.24.4 の `telemetry.cc`)では、ETW が有効化を通知するたびに、止めた印が上書きされる。測定でも、再開した。
- 止め直しは効く。上の 2 つ目の行のとおり、ETW のセッションが始まったあとにもう一度呼ぶと、そのあとのセッションの作成と Run のイベントは 0 件だった。`DisableTelemetryEvents` は、旗を false にするだけの const のメソッドで(1.24.4 の `telemetry.cc` 238〜240 行)、何度呼んでも状態は増えない。製品は、セッションを作るたびに呼ぶ。
- 止め直しで防げないのは、セッションを作ったあと、Run の途中で ETW のセッションが始まる場合。次にセッションを作るまで、その受け手には、Run と破棄のイベントが出る(上の 3 つ目の行)。

**DirectML での測定**。ORT 1.24.4 の DirectML 版(実行プロバイダーを DirectML にしたセッション)と、`DirectML.dll` 1.15.4 を、実際の GPU で動かして測った。入力は 2 通りの合成のモデル(1 つの float を返すだけの恒等のモデルと、Conv・Flatten・Gemm を含む、乱数で作った小さなモデル)で、1 回の実行は、環境を作る → DirectML で 1 セッションを作る → 推論 3 回 → 破棄。記録は、ORT のプロバイダーと、次の `DirectML.dll` の 2 つのプロバイダーを、1 つのセッションで受けた(`tracerpt` で読んだ。手元のデータは使っていない。測った PC のイベントの中身は書かない。元のファイルは公開していない)。

- `Microsoft.Windows.AI.MachineLearning.Dml`(GUID `{B731656C-8C57-47C0-B21E-63C341841E3F}`): Microsoft の診断データの収集に使う印(Microsoft Telemetry のグループ)を持つ。
- `Microsoft.Windows.AI.MachineLearning.Dml.Diagnostics`(GUID `{66FC1D9D-8233-4EE4-ACD0-52BCB87CA3D5}`): 上の印を持たない。測った範囲で、イベントは出なかった。
- 2 つの GUID は、`DirectML.dll` の中のバイト列から取った(名前から計算した値とは合わなかった。明示された値)。なお、セッションを作る時点で、`DirectML.dll` の中に見当たらないもう 1 つのプロバイダー(GUID `{F1FF64EF-FAF3-5699-8E51-F6EC2FBD97D1}`)が登録されたが、出所は特定できておらず(未確認)、イベントは出なかった。

次の表は、1 回の実行の間に、このプロセスが出したイベントの件数。

| 呼ぶ時期 | 恒等のモデル | Conv・Gemm のモデル |
|---|---|---|
| 呼ばない | 23 | 23 |
| 環境を作った直後に `DisableTelemetryEvents` を呼ぶ | 7(環境を作る瞬間の ORT の 6 件と、DirectML の `ProcessInfo` 1 件) | 7(同じ) |
| セッションを作った直後に呼ぶ | 15(呼ぶ前の分。呼んだあとは 0 件) | 測っていない |
| 環境を作った直後に呼び、そのあとに ETW のセッションを始める | 測っていない | 17(DirectML の `ProcessInfo` 1 件と、ORT のセッション以降の 16 件) |
| 上の続きで、ETW のセッションを始めたあとにもう一度呼ぶ | 測っていない | 1(DirectML の `ProcessInfo` だけ) |

- DirectML の `ProcessInfo` は、どの呼び方でも 1 件出た。`DisableTelemetryEvents` を、環境のあとにも、セッションのあとにも、ETW の開始のあとにも呼んだが、減らなかった。件数の差は、ORT のプロバイダーの分だけだった。ORT のプロバイダーだけを受けた実行と、`DirectML.dll` のプロバイダーだけを受けた実行でも確かめた(後者は、どの呼び方でも 1 件)。
- ORT のプロバイダーの動きは、CPU の実行(上の表)と同じ形だった。環境を作る瞬間の 6 件(4 種。`RegisterEpLibrary` が 2 組)は止まらず、そのあとは、呼んだ時点から止まった。DirectML では、このほかに ORT の `ExecutionProviderEvent` が、DirectML を設定した時点で 1 件出る(止める前なら出る)。
- Conv と Gemm を含む合成のモデルでも、`DirectML.dll` のプロバイダーが出したのは `ProcessInfo` だけだった。演算ごとのイベントの有無は、このモデルの大きさ・形の範囲で見た。SigLIP2 での出力は測っていない(未確認)。
- 1.24.4 の `DriverInfo` は、表示アダプターの全部の名前とドライバの版。1.24.4 の `ProcessInfo` には、CPU の名前とメモリの量は無い。

**Windows の受け手**。`Diagtrack-Listener` は、Windows の診断データの収集(DiagTrack)の名前を持つ ETW のセッションで、Windows が作る(確かめたのは、測った PC でこの名前のセッションが動いていること。収集の仕組みとの関係は名前からの推定)。測った PC では、これが、上の GUID を、キーワード `0x800000000000`(KeywordsAny)、レベル 255 で、有効にしている(`logman query -ets` で確かめた)。このキーワードだけで受けると、上の表のうち出たのは EvaluationStart/Stop だけで(1 回の実行で 6 件)、環境を作った直後に止めると 0 件になった(1.24.4)。環境を作る瞬間の 4 種と、セッションの作成のイベントは、このキーワードでは受け取られなかった(キーワード `0x400000000000` で受けたときは出た)。`Diagtrack-Listener` が受けたイベントを Microsoft へ送るかどうかは、確かめていない(Windows の診断データの設定と、Microsoft 側の扱いによる)。

**ネットワークの DLL を読むか**。製品が同梱する ORT の DLL(1.24.4 の `onnxruntime.dll`・`onnxruntime_providers_shared.dll`)と DirectML の DLL(1.15.4 の `DirectML.dll`)、それに、以前同梱していた 1.31.1 の CUDA 版(`onnxruntime.dll`・`onnxruntime_providers_shared.dll`・`onnxruntime_providers_cuda.dll`・`onnxruntime_providers_tensorrt.dll`)の、静的・遅延読み込みのインポート表を、PE ファイルを読んで調べた。ネットワークの DLL は 1 つも無かった。遅延読み込みは、1.31.1 の `onnxruntime.dll` が `shell32.dll`、1.24.4 の `onnxruntime.dll` が `d3d12.dll`・`directml.dll`・`dxgi.dll` だった。1.24.4 と 1.31.1 の `onnxruntime.dll` の中に、`wininet`・`winhttp`・`1ds` など、通信の部品の名前の文字列も無かった(実行中に `LoadLibrary` で読む DLL は、インポート表からは見えないため、文字列でも確かめた)。つまり、今の公式ビルドは、ETW の出力だけで、直接の通信はしていないように見える。ただし、`Privacy.md`(1.31.1)は「公式のリリースは 1DS で送る」と書いている(1.24.4 の `Privacy.md` には 1DS の記述が無い)。文書とバイナリが食い違っているので、版を上げたときに、バイナリを見張るテストを置く。

## 結果

- ORT の診断イベントは、環境を作った直後から止まり、セッションを作るたびに止め直す。作ったあとの Run の途中で始まった ETW のセッションには、次にセッションを作るまで、Run と破棄のイベントが出る。止められない所は、README の「約束」の節に書く。
- 版を上げたり自前でビルドしたりして、同梱の DLL にネットワークの DLL のインポートが入ると、`OrtTelemetryGuardTests` が落ちる。
- ORT の環境・オプション・セッションを、`OrtSessions.cs` の外で作る書き方を足すと、同じテストが落ちる。ORT の名前空間を、一覧にないファイルが使い始めても落ちる。すり抜けやすい書き方(`new(...)`、`SessionOptions.Make…`)を含めて、例で確かめている。
- 禁じた DLL を読み込む DLL が入ると落ちることを、実物の `winhttp.dll`(通信の DLL を静的に読む)と、手で組んだ小さな PE(静的・遅延読み込みの両方)で確かめている。インポート表の読み取りが読めない形(PE でない・表が終わらない・名前が終わらない・遅延読み込みの古い形式)は、空を返さず例外になる。
- 止められない物が増えたときは、上の表に行を足し、根拠に測定を足して、README の同じ節に 1 文足す。DirectML の DLL の ETW は、この形で足した(0055)。

## 見直す合図

- 同梱の ORT が 1DS を含む(通信の DLL のインポートが出る・`Privacy.md` どおりの形になる)。このときは、`ORT_DISABLE_TELEMETRY=1` を、最初の ORT の呼び出しより前に設定することと、`--no_telemetry` の自前のビルドを、改めて比べる。
- 環境を作る瞬間のイベントを、止めたくなる(出る内容が増える、`DriverInfo` に載る情報が増える)。自前のビルドを検討する。
- `Diagtrack-Listener` の受けたイベントが、Microsoft へ送られることが分かる(または、送られないことが分かる)。README の書き方を直す。
- `DirectML.dll` の ETW を止める手段が見つかる。または、`DirectML.dll` の使用許諾条件の 2 項 a)(使い方の情報を集めて送ることがある)が、実際に何を送るのかが分かる。README の書き方と、0055 の判断を直す。
- 実際のモデルで、出るイベントの中身を測る機会があったとき。画像や検索語に近い情報が出るなら、約束の文との関係を、改めて決める。
