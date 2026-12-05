# 0044. VC++ のランタイムは、アプリのフォルダに同梱する

状態: 採用

## 背景

使う人から見た問題は、たとえば次のとおり。友人が、ゲームしか入れていない新しい Windows の PC に、配布の zip を展開して起動する。すると、画像の処理が始まらず「VCRUNTIME140_1.dll が見つからない」と出る。あるいは、VLM(画像から文字・説明文・タグを作る AI モデル。0018)の llama-server(0017)が起動せず、説明文が作られない。開発機には Visual Studio があり、VC++ のランタイムが入っているので、この失敗に気づけない。

VC++ のランタイムは、Visual C++ でビルドされたプログラムが使う、C++ の標準ライブラリなどの DLL である(`msvcp140.dll`・`vcruntime140.dll` など)。配布物のうち、ONNX Runtime(0011)と llama.cpp(0017)の DLL は、これを使う。

self-contained の .NET(.NET のランタイムを同梱する形。0042)が持つのは、`vcruntime140_cor3.dll`(.NET 自身のための、名前の違う写し)だけで、ONNX Runtime と llama.cpp の分は含まれない。

配布物の DLL は、アプリの exe と同じフォルダに平らに置く(0042)。実行時は、PATH を DLL の検索から外す(0015)。VC++ のランタイムが無い PC では、PATH からも System32 からも拾えない。

## 決定

VC++ のランタイムの DLL を、アプリのフォルダ(exe の隣)に同梱する(app-local の配置)。同梱する版は、部品(ONNX Runtime・llama.cpp など)を替えるときに、その時点の最新の GA(正式版。試験版でないもの)の再配布を選ぶ。今の版は 14.52.37029.0。

- 同梱するのは、次の 5 つ(x64)。ファイルの版は 14.52.37029.0。変更せずに置く。
  `msvcp140.dll`・`msvcp140_1.dll`・`msvcp140_atomic_wait.dll`・`vcruntime140.dll`・`vcruntime140_1.dll`(合計 973,600 バイト)
  `msvcp140_atomic_wait.dll` は、今の部品が import しないが(下の表)、ORT や llama.cpp を替えたときに要ることがあり、58,736 バイトと小さいので、5 つを組で置く。
- 取得元は、Microsoft の再配布パッケージ `VC_redist.x64.exe`(WiX Burn の 1 つの exe)。URL と、パッケージの SHA-256 は、`tools/runtime/Get-Runtime.ps1` の定数に書く。取り出しは、パッケージを実行せずに、Windows に入っている `expand.exe` だけで行う。
  1. パッケージの中で、いちばん大きい cab(MSCF の署名を持つ塊)を切り出して展開する。
  2. 中の `a4`(x64 の CRT の cab)を展開する。
  3. 表の名前に `_amd64` を付けたファイルを、名前を戻して取り出す。
  取り出しは、この版のパッケージの作りだけに合わせてあり、一般化しない。作りが違えば、途中のどこかで止まる。最後に、取り出した 5 つの SHA-256 を、許可の表と突き合わせる。
- 取れない(URL が無くなった)・取り出せない・SHA-256 が違うときは、何も置かずに止まり、手で置く案内を出す(`Get-Runtime.ps1`)。
- 置き場は `runtime/vcruntime/<版>/`(Git に入れない。llama.cpp の一式と同じ)。同じフォルダの `SOURCE.txt` に、取得元・版・SHA-256 を書く。
- ビルドが、名前を 1 つずつ指定して exe の隣にコピーする(`build/OhanamiVcRuntime.targets`)。コピー元が 1 つでも無ければ、ビルドが失敗する。開発のビルドも配布も同じ置き方である(0042)。
- 配布物に入ってよいファイルとして、許可の表(`tools/release/allowed-files.tsv`)に SHA-256 つきで 5 行を置く。
- 自己検査(0015)は、これらの DLL がどこから・どの版で読まれたかを報告に載せる(`NativeSelfCheck.ReportedPrefixes`)が、違反にはしない。
- 部品を替えるとき(ONNX Runtime・llama.cpp・.NET の版を上げるとき)は、次を行う。
  1. その時点の最新の GA の再配布パッケージに、版・URL・SHA-256・表の 5 行を替える。
  2. 同梱する部品の PE のヘッダを読み、MSVC でビルドされた部品が、同梱する版より新しい道具でビルドされていないことを確かめる(読み方は、下の「最小の版」)。

## 検討した案

- **利用者に、VC++ の再配布パッケージ(`vc_redist.x64.exe`)を先にインストールしてもらう**: Microsoft が推奨する中央配備である。Windows Update で更新される利点がある。ただし、zip を展開して実行する形(0042)と合わない。インストールには管理者の権限が要る。今回は採らない。
- **OS(System32)にあるものに頼る**: 新しい PC には無いことがある。開発機では動くので、失敗に気づけない。
- **System32 の DLL をコピーして同梱する**: 再配布の対象は、Visual Studio の再配布のフォルダと、Microsoft が配るパッケージに限られる。OS の中身は対象でない。
- **ONNX Runtime と llama.cpp を、ランタイムを静的に取り込む設定で自分でビルドし直す**: 配布元のビルドを使う決定(0017・0020)に反する。ビルドと保守の費用が大きい。
- **Visual Studio 2022 の再配布のフォルダ(`VC\Redist\MSVC\<版>\x64\Microsoft.VC143.CRT\`)から写す**: 版が、手元の Visual Studio に入っている物(14.44)に縛られ、`ggml-vulkan.dll` のビルド(14.51)に届かない。ビルドする PC に Visual Studio が要り、CI のランナーのイメージの中身にも左右される。
- **Visual Studio 2026 の再配布のフォルダから写す**: 版は足りる。ただし、ビルドする人に Visual Studio 2026 を入れてもらうことになり、取得元がランナーのイメージの中身に左右されるのは同じである。
- **パッケージのインストーラを実行して取り出す**(`/layout` など): 取り出しに実行が要り、実行する物の SHA-256 を信じる範囲が広がる。パッケージの中身を、実行せずに展開する方が、確かめる範囲が狭い。
- **7-Zip や Python で取り出す**: 道具の追加が要る(依存は最小限)。`expand.exe` で足りるので採らない。
- **ビルドの版に届かない 14.44.35211 を同梱する**: 規則を文字どおりには満たさない(`ggml-vulkan.dll` は 14.51、ORT は 14.44 の記録 35224 で、14.44.35211 のビルド番号より新しい)。規則を満たす版を、実行せずに取り出せるので、採らない。

### 要る DLL と、持ち主

配布物のうち、DLL と exe の 284 個(同梱する 5 つ自身と、マネージドのものを含む)について、通常の import の表と、遅延ロードの import の表を読んだ。表は、そのファイルが起動時に読み込む DLL の名前の一覧である。

| 持ち主 | 要る DLL |
|---|---|
| `onnxruntime.dll` | `msvcp140`、`msvcp140_1`、`vcruntime140`、`vcruntime140_1` |
| `onnxruntime_providers_shared.dll` | `vcruntime140` |
| `llama.dll`・`llama-common.dll`・`llama-server-impl.dll`・`ggml-vulkan.dll` | `msvcp140`、`vcruntime140`、`vcruntime140_1` |
| `ggml.dll`・`ggml-base.dll`・`ggml-cpu-*.dll`(14 個)・`mtmd.dll` | `msvcp140`、`vcruntime140` |
| `llama-server.exe` | `vcruntime140` |

`msvcp140_atomic_wait.dll` を import するファイルは、今は無い(ORT の CUDA 版の DLL が使っていた)。5 つの間にも import がある(`msvcp140`・`msvcp140_1`・`msvcp140_atomic_wait` が `vcruntime140` を、`msvcp140` と `msvcp140_atomic_wait` が `vcruntime140_1` を、`msvcp140_1` と `msvcp140_atomic_wait` が `msvcp140` を要る)。

アプリの exe・.NET のネイティブ(coreclr・clrjit・hostfxr など)・WPF のネイティブは、UCRT の API セット(`api-ms-win-crt-*`)だけを使う。UCRT は Windows 10 以降の OS の部品なので、再配布しない(Microsoft の文書による)。Skia・SQLite・DirectML は、VC++ の 5 つを import しない。VC++ の 5 つ以外に、配布物にも System32 にも無い DLL を要求するファイルは、0 個だった。

### 最小の版

Microsoft の文書は、再配布ファイルは、アプリの部品を作った最新のビルドツール以上の版でなければならない、と定める。下の表で、部品を作った道具の版を、PE のヘッダ(リンカの版と、Rich ヘッダのコンパイラの記録のうち、ビルド番号の最大)から読んだ。

| 対象 | 作った道具 | 読み取り方 | 14.52.37029 |
|---|---|---|---|
| ONNX Runtime 1.24.4(`onnxruntime.dll`) | MSVC 14.44 | リンカの版 14.44、コンパイラの記録の最大 35224 | 満たす |
| `ggml-vulkan.dll` | MSVC 14.51 | リンカの版 14.51、コンパイラの記録の最大 36260 | 満たす |
| llama.cpp の、そのほかの DLL・exe | MSVC ではない | コンパイラの記録が無い(リンカの版は 14.0)。`llama-server --version` は、Vulkan 版では読んでいない | 対象外 |

「ビルドツール」が、コンパイラの記録のことか、ツールセットの版(14.xx)のことかは、文書から決められなかった。14.52.37029 は、どちらの読み方でも、上の 2 つより新しい(ビルド番号は 37029 > 36260・35224、版は 14.52 > 14.51・14.44)ので、読み方を決めなくてよい。

部品を替えるときの確認は、この表を同じ読み方で作り直し、MSVC でビルドされた部品の記録が、同梱する版より新しくないことを見る。新しければ、同梱する版を、さらに新しい GA に替える。

### 14.52.37029.0 を exe の隣に置いて測ったこと

14.52.37029.0 の 5 つを exe の隣に置いた、配布物と同じ並び(publish の出力の写し)の `Ohanami.Embedder.exe`・`llama-server.exe` と、アプリの親のプロセスの代わりの exe で、実際に動かした。何を測るか: 動かしたプロセスの、読み込まれた VC++ のモジュールの場所と版、動作の成否。画像・テンソルは作った物で、手元のスクリーンショットは使っていない。短い実行である(実物のアプリでの通しは、次の節)。

| 対象 | 実行 | 結果 | 読まれた VC++ |
|---|---|---|---|
| `Ohanami.Embedder.exe`(ORT 1.24.4・DirectML。GPU は RTX 3070) | 合成のテンソルで 10 回 | 10 回とも成功。1152 次元、非有限 0、L2 ノルム 1.0 | アプリのフォルダの 14.52.37029.0(4 つ) |
| `llama-server.exe`(Vulkan。`ggml-vulkan.dll`) | 起動して、合成の PNG 3 枚(大きさと縞が違う) | /health が OK、3 枚とも HTTP 200 で、説明文が返った | アプリのフォルダの 14.52.37029.0(3 つ) |
| 親の側の代わり(テキストのエンコーダ。CPU の ORT 1.24.4、アプリと同じセッションの設定) | 合成の id 列で 10 回 | 環境・セッション作成・10 回の推論が成功 | アプリのフォルダの 14.52.37029.0(4 つ) |

3 つとも、System32 の物(14.51.36247.0。開発機)でなく、アプリのフォルダの物が読まれた。`msvcp140_atomic_wait.dll` は、どのプロセスにも読まれなかった。.NET が先に VC++ を読むことは無かった(ORT を作る前の時点で、VC++ のモジュールは 0 個)。

確かめていないこと: import の全シンボルが 14.52 の export にあるかを、表で突き合わせてはいない(動かした範囲では、欠けは出なかった)。`vcruntime140_cor3.dll`(.NET 自身の物で、14.44.35211.0 のまま。VC++ の 5 つには入らない。許可の表では「.NET ランタイム」)との同居。

### 実物のアプリで、通しで動かして測ったこと

実物のアプリ(`Ohanami.App.exe`)に、14.52.37029.0 の 5 つを exe の隣に置いて、合成した画像のインデックスを作らせ、その間の 3 つのプロセスのモジュール一覧を記録した。測ったのは手元の RTX 3070 の PC で、各 1 回ずつ。元のデータは公開していない。何を測るか: 動いている 3 つのプロセスの、読み込まれた VC++ のモジュールの場所と版。

| プロセス | 読まれた VC++ |
|---|---|
| アプリ(`Ohanami.App.exe`) | アプリのフォルダの 14.52.37029.0(`MSVCP140`・`MSVCP140_1`・`VCRUNTIME140`・`VCRUNTIME140_1` の 4 つ) |
| `Ohanami.Embedder.exe` | 同じ(4 つ) |
| `llama-server.exe`(`--list-devices` の 1 回と、サーバの 1 回) | アプリのフォルダの 14.52.37029.0(`MSVCP140`・`VCRUNTIME140`・`VCRUNTIME140_1` の 3 つ) |

- 3 つとも、System32 の物でなく、アプリのフォルダの物が読まれた。
- **IME を載せた状態でも、同じだった**(アプリだけを起動し、モジュールの一覧を記録した別の 1 回)。Google 日本語入力(3.35.6350.0。`GoogleIMEJaTIP64.dll`)が、アプリの起動から 883 ミリ秒でアプリのプロセスに載り、ONNX Runtime は 2500 ミリ秒で読まれた。その状態でも、System32 の VC++ は読まれず、ONNX Runtime が使った VC++ も、アプリのフォルダの物だった。測ったのは、この IME 1 つで、ほかの IME は、測っていない。

### 取得元

パッケージ(`VC_redist.x64.exe`。Microsoft の配布元の 1 つの URL。`Get-Runtime.ps1` の定数)の SHA-256 は `9c02c9ed120f671b900e6b9471d890e3b2414117a7e53f4ae2e855466fa2b7c9`(18,863,624 バイト)。Microsoft の署名(Authenticode)は、取り出した 5 つとも有効で、ファイルの版は 14.52.37029.0 である。

| ファイル | SHA-256 |
|---|---|
| `msvcp140.dll` | `59d325227321d52b9a523ea401ce6787a5d59f78229a0ff3a6f124e5d3445685` |
| `msvcp140_1.dll` | `1c6522f4d005539109aa040f063659704bfda94a224142f50942573cfbcf7ec9` |
| `msvcp140_atomic_wait.dll` | `8b10c6bd4c3c427ce7c8be96ef0fef0f8187bc236962be62a03caef834b37dcd` |
| `vcruntime140.dll` | `eb1ee979bf02324712346e5bdbfc59c785388bc50d18cc2688aae4b0734915a0` |
| `vcruntime140_1.dll` | `a14b4a42a2c6df04d6d53a8340816023d953406f7f3d94996c7cab30c414ff63` |

パッケージの中の cab は、18,223,522 バイト(パッケージの先頭から 629,952 バイト目)で、展開すると `a0`〜`a5` の 6 つの cab ができる。x64 の CRT は `a4` で、中身は 12 ファイル、名前はすべて `*.dll_amd64` である。

`vcruntime140_cor3.dll`(.NET が同梱する、名前の違う写し)は、VC++ の 5 つとは別の物で、14.44.35211.0 のままである。この版の `vcruntime140.dll` とは、バイト列が違う。

### 文書に書いてあること

法的な判断ではなく、Microsoft の文書に書いてあることを写す。

- 再配布してよいファイル(Redistribute Visual C++ Files、Visual Studio 2022 Redistribution の「Distributable List」): Visual Studio の `VC\redist` のフォルダとその下のファイルは、変更せずに、プログラムと一緒に配布してよい。ただし `debug_nonredist` の下は配布できない。
  同じ一覧に、「再配布パッケージは、Latest supported Visual C++ Redistributable downloads と Download Visual Studio Tools からも得られる。再配布パッケージ・マージモジュール・それらのページから得た個別のバイナリの配布は、Visual Studio のライセンスを持つ利用者に限られ、そのライセンスの条件に従う」という文がある。パッケージから取り出した DLL を配る根拠は、この文である。
- app-local の配置(Determine which DLLs to redistribute): 「アプリと同じディレクトリに置く、ローカルの配備に使ってよい」。ただし、更新の責任が配る側に移るので推奨されず、中央配備(再配布パッケージ)が推奨されている。
- 版(同じ文書と C++ binary compatibility): 再配布ファイルは、使ったツールセットと同じか新しい版であること。2015・2017・2019・2022 の再配布ファイルは互いに互換で、新しいものが古いツールセットのアプリに使える。逆は未サポート。
- Visual Studio 2022 Community の使用許諾条件(第 4 節 DISTRIBUTABLE CODE。取得元の製品の条件): 再配布のリストにあるコードのオブジェクトコードを、自分のアプリと一緒に配布してよい。配布する側が守る要件は 2 つ。(1) 配る DLL に、アプリが重要な主要機能を足すこと。(2) 配布する人と利用者に、この使用許諾と同じ程度に、配る DLL を保護する条件に同意させること。禁止は 3 つ。(1) 試験版(Preview・Beta)の部品の配布。(2) Microsoft の商標を、アプリの名前などに使うこと。(3) 配る DLL を、ソースの開示などを求めるライセンスの対象にすること(「Excluded License」)。Community の使用許諾は、個人が自分のアプリを開発・テストするために使うことを認める。
- 配る DLL の使用許諾は、Visual Studio 2022 Community の物のままにする(`licenses/VisualStudio2022-Community-license.txt`)。14.52.37029.0 の DLL が、VS 2022 の再配布の一覧の対象かどうか(版が、VS 2022 の一覧の版の範囲に入るか。VS 2026 の再配布の一覧が、同じ DLL を指すか)は、確かめていない。法的な解釈ではなく、条文を読んだもの。弁護士の確認はしていない。
- 一次の資料:
  - https://learn.microsoft.com/en-us/cpp/windows/redistributing-visual-cpp-files
  - https://learn.microsoft.com/en-us/cpp/windows/determining-which-dlls-to-redistribute
  - https://learn.microsoft.com/en-us/visualstudio/releases/2022/redistribution
  - https://learn.microsoft.com/en-us/cpp/windows/latest-supported-vc-redist(最新の再配布パッケージの取得元)
  - https://learn.microsoft.com/en-us/cpp/porting/binary-compat-2015-2017
  - https://visualstudio.microsoft.com/license-terms/vs2022-ga-community/(本文は、ページに埋め込まれた文書 `https://visualstudio.microsoft.com/wp-content/uploads/2021/11/Visual-Studio-2022-Community-License-EN.docx`。インストールされた製品のパッケージの `license` の項も、同じ URL を指す)

### 探索の実測

アプリのフォルダに 5 つを置くと、実際に読まれるのが、そのフォルダの物になることを確かめた。PATH と System32 の VC++ ランタイム(14.51.36247.0)がある開発機で、実行中のプロセスのモジュール一覧から、ロードされた DLL のパスを読んだ。

| 対象 | 同梱なし | アプリのフォルダに 5 つを置く |
|---|---|---|
| `llama-server.exe`(publish の出力のまま。実物のモデルで起動し、`/health` が 200) | System32(14.51.36247.0) | exe の隣(14.44.35211.0 を exe の隣に置いて測った) |
| アプリのプロセスと同じ設定(0015)で ONNX Runtime・実行プロバイダ(測ったときは CUDA 実行プロバイダ。今の配布物の DirectML では測っていない)を動かすテスト(5 つすべて) | System32(14.51.36247.0) | アプリのディレクトリ(14.44.35211.0 をアプリのディレクトリに置いて測った)。テストは通った |

アプリの側は、0015 の検索パスの設定(アプリのディレクトリ・`AddDllDirectory`・System32)で、アプリのディレクトリが先頭に来る。llama-server は別プロセスなので 0015 の設定の対象外で、通常の探索(exe の隣が先)で拾う。

## 結果

- VC++ のランタイムが無い PC でも、zip を展開して起動できる(Windows サンドボックスで 1 回、確かめた)。GPU なし・ネットワークなしの環境で、配布物を展開して起動した。元のデータは公開していない。何を測るか: 起動の成否と、アプリが読んだ VC++ のモジュールの場所と版。
  - System32 に `msvcp140.dll` と `vcruntime140.dll` は無かった。あったのは、`msvcp140_clr0400.dll`・`vcruntime140_clr0400.dll`・`vcruntime140_1_clr0400.dll`(どれも 14.32.31326.0)だけ。
  - アプリが読んだ VC++ の 4 つ(`MSVCP140`・`MSVCP140_1`・`VCRUNTIME140`・`VCRUNTIME140_1`)は、どれもアプリのフォルダの 14.52.37029.0 だった。起動のエラーは無く、本体の窓が出た。
  - 範囲は、アプリのプロセスだけ。画像の特徴ベクトルの子と `llama-server.exe` は、GPU が無いので、ほとんど動かず(0054)、子が読んだ VC++ は観測していない。ここで測ったのは、Windows サンドボックス 1 回で、ほかの「まっさらな」PC(実物の PC・GPU のある PC)は、測っていない。
- zip が約 0.9MiB(973,600 バイト)増える。
- ビルドする人は、Visual Studio が要らない。`Get-Runtime.ps1` が、Microsoft の配布元から、約 19MB のパッケージを 1 つ取る(ネットワークに出るのは、ビルドする人の PC だけ。利用者の PC は、この取得に関わらない)。
- 取得元の URL が将来無くなると、`Get-Runtime.ps1` が止まり、手で置く案内を出す。表の SHA-256 は変わらないので、同じ版の DLL を別の道で得れば、置いて続けられる。
- DLL の更新の責任が、配る側に移る。app-local の DLL は Windows Update で更新されない。VC++ のセキュリティ更新があれば、配布物を作り直す。
- 同じ名前の DLL が、アプリの DLL より先に、別のモジュール(IME・常駐ソフトの注入など)から System32 の物としてロード済みだと、ローダーは同名のロード済みの物を使う。そのとき System32 の版が、ONNX Runtime のビルドの版(14.44.35224)より古いと、ONNX Runtime が動かない可能性がある(推測。Google 日本語入力を載せた開発機では起きなかった。ほかの IME・常駐ソフトは、測っていない)。自己検査の報告に、読み込まれた DLL のパスと版が残るので、原因を追える。
- 使用許諾条件の 2 つの配布の要件のうち、(2)(利用者への条件)に沿った表示は、配布物の `THIRD-PARTY-NOTICES.md` に書く(0045)。
- ビルドが、`runtime/vcruntime/<版>/` を要る。ない環境では、ビルドが失敗する(llama.cpp の一式と同じ)。

## 見直す合図

- ONNX Runtime・llama.cpp・.NET を替えたとき。最新の GA の再配布に替え、作った道具の版(PE のヘッダ)と、要る DLL の一覧を、同じ手順で読み直す。
- 取得元のパッケージの URL が無くなったとき、またはパッケージの作り(cab の入れ子・ファイルの名前)が替わったとき。
- 同梱している版で、DirectML の推論か Vulkan 版の llama-server が動かなかった・不安定だったとき。
- VC++ ランタイムのセキュリティ更新が出たとき。
- 使用許諾が、VS 2022 の物のままでよいかを、確かめられたとき(今は確かめていない)。VS 2026 の物が要ると分かれば、`licenses/` と `THIRD-PARTY-NOTICES.md` を替える。
- まっさらな Windows で、同梱したのに起動しない報告が出たとき。上の「先に読み込まれる」場合が原因の可能性がある。中央配備への切り替えも検討する。
