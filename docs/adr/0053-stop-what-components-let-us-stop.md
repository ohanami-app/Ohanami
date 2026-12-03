# 0053. 部品が出す診断の出力は、止められる物を止め、止められない物は README に書く

状態: 採用

## 背景

Ohanami は、画像・検索語・インデックスが PC の外に出ないことを約束している(README の「約束」)。この約束は、Ohanami のコードが何を送るかについてのもので、同梱している部品(ライブラリや DLL)が自分で出す記録は、別に確かめる必要がある。使う人から見た問題は、たとえば次のとおり。

- ファイアウォールのログを見て、Ohanami がどこにも接続していないことを確かめた。それでも、「部品が、Windows の仕組みを通して、PC の使用状況を誰かに渡していないか」は、ファイアウォールのログには出ない。
- 診断の記録に、使っている GPU の名前やドライバの版が含まれていると知った。画像の中身ではないが、約束の文を読んだ人が期待する範囲に入るのか、分からない。

画像の特徴ベクトルを計算する ONNX Runtime(以下 ORT。モデルを動かす Microsoft のライブラリ)の公式ビルドは、診断のイベントを、ETW(Event Tracing for Windows。プログラムが記録(イベント)を出し、受け手のセッションが受け取る、Windows の仕組み)に出す。ORT の NuGet パッケージの `Privacy.md` は、Windows の診断データの収集(Windows 側の判断で、同意の設定に従って Microsoft へ送られうる)と、1DS(Microsoft の、HTTPS で直接送る収集の部品)の 2 通りを書いている。

同梱する部品が変わると、止められる物も変わる。たとえば、ORT の DirectML 版が使う DirectML(Windows の GPU 推論の部品)の DLL(`DirectML.dll`)は、ETW のイベントを出す API を読み込む(インポート表の `api-ms-win-eventing-provider`)。そのため、部品ごとに「止められるか」を調べて、結果を同じ場所に残す必要がある。

## 決定

**部品が出す診断の出力は、止める API があれば、アプリの中で止める。止められない物は、止められないと README の「約束」の節に書く。** 約束の文は変えない。

出力の元ごとの扱いは、次の表に 1 行ずつ足す。

| 出力の元 | 出る先 | 扱い | 止められない所 |
|---|---|---|---|
| ORT(`onnxruntime.dll`) | ETW | 止める。環境を作った直後に `DisableTelemetryEvents` を呼ぶ(`OrtSessions.EnsureEnv`) | 環境を作る瞬間に出る 4 種のイベントと、あとから ETW のセッションが始まったときの再開 |

ORT の部分は、次のとおり。

- ORT の環境とセッションは、`OrtSessions`(`src/Ohanami.Core/Embedding/OrtSessions.cs`)だけが作る。`EnsureEnv` が、環境を初めて作ったあとに `DisableTelemetryEvents` を 1 回呼ぶ。環境を作れずに例外になったときは、止めた印を付けず、次の呼び出しで作り直す。
- 同梱の ORT のネイティブ DLL(`onnxruntime*.dll`。`DirectML.dll` があればそれも)が、ネットワークの DLL(winhttp・wininet・ws2_32・wsock32・urlmon・webio)を、静的なインポートにも、遅延読み込み(使うときに読む形)のインポートにも持たないことを、テストで見張る(`OrtTelemetryGuardTests`)。
- ORT の環境・セッション・オプションを `OrtSessions` の外で作る式がないことも、同じテストが、製品のソースを読んで見張る。

## 検討した案

| 案 | 採らなかった理由 |
|---|---|
| 何もしない | 既定のまま、セッションの作成・推論・破棄のたびにイベントが出る。ETW の受け手(Windows の診断データを集める仕組みなど)がいれば、受け取られる |
| 環境を作る前に止める | ORT の止める API は、環境(`OrtEnv`)のメソッドで、環境ができたあとにしか呼べない。環境変数や設定ファイルで先に止める手は、ETW の出力には無い(`Privacy.md` が挙げる止め方は、ビルド時の `--no_telemetry`、1DS だけに効く環境変数、実行時の API。1.24.4 の `telemetry.cc`(全 785 行)に、環境変数やレジストリを読む所は無かった) |
| ORT を自前でビルドする(`build.py --no_telemetry`) | 環境を作る瞬間のイベントも出なくなる。ただし、ORT のビルドと配布の保守が増える。今は、止められない範囲が小さく、出る内容も限られている(根拠)ので、採らない |
| Windows 側の設定で、ORT の記録の受け手を止める | 利用者の PC の設定を、アプリが書き換えることになる。しない |
| 環境変数 `ORT_DISABLE_TELEMETRY=1` を設定する | `Privacy.md`(1.31.1)は、1DS の収集に効くと書き、ETW(TraceLogging)の出力には使わないと書く。同梱の DLL に 1DS が入っている形跡は、今は無い(根拠)。入ったときに足す(見直す合図) |

## 根拠

測ったのは、手元の PC(Windows 11 Pro 10.0.26300。管理者ではなく、`Performance Log Users` のメンバー)で、ORT 1.31.1(CUDA 版のパッケージ)と ORT 1.24.4(DirectML 版のパッケージ)の `onnxruntime.dll`。入力は、手で作った、1 つの float を返すだけの合成のモデルで、CPU の実行(GPU は使わない)。子プロセスが、環境を作る → セッションを作る → 推論 3 回 → セッションの破棄、の順に動き、各段に印を付ける。その間、ORT の ETW のプロバイダー(GUID `{3A26B1FF-7484-7484-7484-15261F42614D}`。1.24.4 のソースの `telemetry.cc` にある)に、`logman` でユーザーモードのセッションを開いて、`tracerpt` で読んだ。手元のデータ(画像・DB)は使っていない。実際のモデル(SigLIP2)での出力は測っていない。

**何が出るか**(止めないとき)。1 回の実行で、1.24.4 は 20 件、1.31.1 は 21 件。

| 段 | イベント | 中身(今回見えた範囲) |
|---|---|---|
| 環境を作る | ProcessInfo・RegisterEpLibraryStart・RegisterEpLibraryEnd・DriverInfo | ORT の版・実行プロバイダーの名前・GPU の名前とドライバの版 |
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

- 環境を作った直後に呼んでも、環境を作る瞬間の 4 種(1.24.4 は DirectML の登録も含めて 6 件)は、呼ぶより前に出ているので止まらない。止まるのは、そのあとのイベント。
- あとから始めた ETW のセッションには、止めたはずのイベントが出る。ORT のソース(1.24.4 の `telemetry.cc`)では、ETW が有効化を通知するたびに、止めた印が上書きされる。測定でも、再開した。

**Windows の受け手**。測った PC では、`Diagtrack-Listener` という ETW のセッションが、上の GUID を、キーワード `0x800000000000`(KeywordsAny)、レベル 255 で、有効にしている(`logman query -ets` で確かめた)。このキーワードだけで受けると、上の表のうち出たのは EvaluationStart/Stop だけで(1 回の実行で 6 件)、環境を作った直後に止めると 0 件になった(1.24.4)。環境を作る瞬間の 4 種と、セッションの作成のイベントは、このキーワードでは受け取られなかった(キーワード `0x400000000000` で受けたときは出た)。`Diagtrack-Listener` が受けたイベントを Microsoft へ送るかどうかは、確かめていない(Windows の診断データの設定と、Microsoft 側の扱いによる)。

**ネットワークの DLL を読むか**。同梱の ORT の DLL(1.31.1 の `onnxruntime.dll`・`onnxruntime_providers_shared.dll`・`onnxruntime_providers_cuda.dll`・`onnxruntime_providers_tensorrt.dll`、1.24.4 の `onnxruntime.dll`・`onnxruntime_providers_shared.dll`・`DirectML.dll`)の静的・遅延読み込みのインポート表を、PE ファイルを読んで調べた。ネットワークの DLL は 1 つも無かった。遅延読み込みは、1.31.1 の `onnxruntime.dll` が `shell32.dll`、1.24.4 の `onnxruntime.dll` が `d3d12.dll`・`directml.dll`・`dxgi.dll` だった。両方の `onnxruntime.dll` の中に、`wininet`・`winhttp`・`1ds` など、通信の部品の名前の文字列も無かった(実行中に `LoadLibrary` で読む DLL は、インポート表からは見えないため、文字列でも確かめた)。つまり、今の公式ビルドは、ETW の出力だけで、直接の通信はしていないように見える。ただし、`Privacy.md`(1.31.1)は「公式のリリースは 1DS で送る」と書いている(1.24.4 の `Privacy.md` には 1DS の記述が無い)。文書とバイナリが食い違っているので、版を上げたときに、バイナリを見張るテストを置く。

## 結果

- ORT の診断イベントは、環境を作った直後から止まる。止められない所は、README の「約束」の節に書く。
- 版を上げたり自前でビルドしたりして、同梱の DLL にネットワークの DLL のインポートが入ると、`OrtTelemetryGuardTests` が落ちる。
- ORT の環境を、`EnsureEnv` を通さずに作る式を足すと、同じテストが落ちる。
- 止められない物が増えたとき(DirectML の DLL の ETW など)は、上の表に行を足し、根拠に測定を足して、README の同じ節に 1 文足す。

## 見直す合図

- 同梱の ORT が 1DS を含む(通信の DLL のインポートが出る・`Privacy.md` どおりの形になる)。このときは、`ORT_DISABLE_TELEMETRY=1` を、最初の ORT の呼び出しより前に設定することと、`--no_telemetry` の自前のビルドを、改めて比べる。
- 環境を作る瞬間のイベントを、止めたくなる(出る内容が増える、`DriverInfo` に載る情報が増える)。自前のビルドを検討する。
- `Diagtrack-Listener` の受けたイベントが、Microsoft へ送られることが分かる(または、送られないことが分かる)。README の書き方を直す。
- 実際のモデルで、出るイベントの中身を測る機会があったとき。画像や検索語に近い情報が出るなら、約束の文との関係を、改めて決める。
