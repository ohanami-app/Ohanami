using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Ohanami.Core.Models;
using Ohanami.Core.Native;

namespace Ohanami.Core.Embedding;

/// <summary>埋め込みの計算の補助(L2 正規化)。</summary>
internal static class Embeddings
{
    /// <summary>
    /// L2 正規化(ノルム 1)。モデルのグラフの中でも正規化されているが、C# 側でも必ず行う(決定。二重でも値はほぼ変わらず、出力の検査の意味もある)。
    /// ノルムが 0・NaN・無限大なら、黙って誤った値を返さず <see cref="InvalidDataException"/>。
    /// </summary>
    public static float[] L2Normalize(ReadOnlySpan<float> v)
    {
        double sum = 0;
        foreach (float x in v) sum += (double)x * x;
        double norm = Math.Sqrt(sum);
        if (!(norm > 0) || double.IsNaN(norm) || double.IsInfinity(norm)) throw new InvalidDataException($"埋め込みのノルムが不正: {norm}");
        var r = new float[v.Length];
        for (int i = 0; i < v.Length; i++) r[i] = (float)(v[i] / norm);
        return r;
    }
}

/// <summary>ONNX Runtime のセッションの作り方と、入出力の検査。</summary>
internal static class OrtSessions
{
    /// <summary>画像側(GPU)の ORT の内部スレッド数(入力が固定の形なので少なくてよい)。</summary>
    public const int ImageIntraOpThreads = 2;

    /// <summary>テキスト側(CPU)の既定のスレッド数(ADR 0011)。</summary>
    public const int TextIntraOpThreads = 4;

    public const int ImageSize = Siglip2ImagePreprocessor.Size;

    /// <summary>
    /// 画像側(DirectML EP)のプロバイダーのオプション。**これが実際に ORT に渡す値そのもの**で、runs.runtime_json にも同じものを記録する(どの設定で作ったか)。
    /// <c>device_id</c> は DXGI(EnumAdapters1)の番号で、<see cref="Ohanami.Core.Gpu.GpuSelector"/> が選んだ GPU の番号(ADR 0054)。既定の 0 は使わない
    /// (0 番が狙った GPU とは限らない)。DirectML EP のそのほかのオプションは、既定のまま。
    /// </summary>
    public static IReadOnlyDictionary<string, string> ImageDmlProviderOptions(int deviceId) => new Dictionary<string, string>
    {
        ["device_id"] = deviceId.ToString(CultureInfo.InvariantCulture),
    };

    /// <summary>
    /// 画像側(GPU)のセッションの設定(プロバイダーのオプションとは別)。runs.runtime_json に記録する。
    /// <c>enable_mem_pattern = 0</c>・<c>execution_mode = ORT_SEQUENTIAL</c> は、DirectML EP の必須の設定
    /// (メモリの使い回しの計画と、ノードの並列の実行は、DirectML EP が対応しない。ORT の文書)。
    /// </summary>
    public static IReadOnlyDictionary<string, string> ImageSessionSettings() => new Dictionary<string, string>
    {
        ["intra_op_threads"] = ImageIntraOpThreads.ToString(CultureInfo.InvariantCulture),
        ["inter_op_threads"] = "1",
        ["graph_optimization_level"] = "ORT_ENABLE_ALL",
        ["enable_mem_pattern"] = "0",
        ["execution_mode"] = "ORT_SEQUENTIAL",
        ["session.disable_cpu_ep_fallback"] = "1",
    };

    /// <summary>
    /// 実際に ORT に渡す値を、1 つの表にしたもの(<c>runs.runtime_json</c> の <c>settings</c>。device_id は選んだ GPU の番号)。
    /// DirectML のオプションは「dml.」、セッションの設定は「session.」を付ける。
    /// </summary>
    public static Dictionary<string, string> ImageExecutionSettings(int deviceId)
    {
        var all = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> kv in ImageDmlProviderOptions(deviceId)) all["dml." + kv.Key] = kv.Value;
        foreach (KeyValuePair<string, string> kv in ImageSessionSettings()) all["session." + kv.Key.Replace("session.", "", StringComparison.Ordinal)] = kv.Value;
        return all;
    }

    /// <summary>画像側を DirectML EP で開く。CPU にノードが落ちたらセッション作成を失敗させる(黙って遅くならない)。設定は <see cref="ImageDmlProviderOptions"/> と <see cref="ImageSessionSettings"/>。</summary>
    public static InferenceSession OpenImageDml(string visualOnnxPath, int deviceId) => TranslateNativeFailure(() => OpenImageDmlCore(visualOnnxPath, deviceId));

    private static InferenceSession OpenImageDmlCore(string visualOnnxPath, int deviceId)
    {
        using var so = NewOptions(ImageIntraOpThreads);
        // DirectML EP の必須の設定。同時に Run を呼ばない(エンコーダが 1 本のワーカーから、排他して呼ぶ)ことも、同じ制約から来る
        so.EnableMemoryPattern = false;
        so.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;
        // DirectML EP で扱えないノードが CPU に黙って落ちて遅くなるのを、例外にして止める
        so.AddSessionConfigEntry("session.disable_cpu_ep_fallback", "1");
        so.AppendExecutionProvider_DML(deviceId);
        InferenceSession session = new(visualOnnxPath, so);
        try
        {
            VerifyImageSession(session);
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    /// <summary>画像側を CPU で開く(GPU が要らないテスト用。製品は GPU 固定)。</summary>
    public static InferenceSession OpenImageCpu(string visualOnnxPath, int threads) => TranslateNativeFailure(() => OpenImageCpuCore(visualOnnxPath, threads));

    private static InferenceSession OpenImageCpuCore(string visualOnnxPath, int threads)
    {
        using var so = NewOptions(threads);
        InferenceSession session = new(visualOnnxPath, so);
        try
        {
            VerifyImageSession(session);
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    /// <summary>テキスト側を CPU で開く。</summary>
    public static InferenceSession OpenTextCpu(string textualOnnxPath, int threads) => TranslateNativeFailure(() => OpenTextCpuCore(textualOnnxPath, threads));

    private static InferenceSession OpenTextCpuCore(string textualOnnxPath, int threads)
    {
        using var so = NewOptions(threads);
        InferenceSession session = new(textualOnnxPath, so);
        try
        {
            Verify(session, "text", typeof(int), [1, Siglip2Tokenizer.ContextLength]);
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    /// <summary>
    /// セッションを作る処理の ORT の失敗を、見分けられるもの(GPU を使えない・アプリのフォルダの DLL が読めない)だけ、平らな文の <see cref="NativeRuntimeException"/> にする
    /// (<see cref="NativeFailure"/>)。見分けられない失敗は、元の例外のまま通す。元の例外は内側に残る(ログに出る)。
    /// </summary>
    internal static InferenceSession TranslateNativeFailure(Func<InferenceSession> open)
    {
        try
        {
            return open();
        }
        catch (Exception e)
        {
            if (NativeFailure.Translate(e, NativeRuntime.ConfiguredDirectory) is { } translated) throw translated;
            throw;
        }
    }

    private static SessionOptions NewOptions(int threads)
    {
        EnsureEnv();
        return new()
        {
            IntraOpNumThreads = threads,
            InterOpNumThreads = 1,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
        };
    }

    /// <summary>
    /// ORT の環境(プロセスに 1 つ)を返し、返すたびに ORT の診断イベント(ETW)を止める(<see cref="OrtEnv.DisableTelemetryEvents"/>。ADR 0053)。
    /// ORT の環境とセッションは、必ずここを通して作る(<c>OrtEnv.Instance()</c> を直接呼ばない。見張りのテストがある)。
    /// <list type="bullet">
    /// <item>止める API は、環境ができてから呼ぶ作りで、環境を作る前には呼べない。だから、環境を作る瞬間に出るイベントは止められない。止まるのは、そのあとのイベント(セッションの作成・推論・破棄)から。
    ///   止められないのは ProcessInfo(ORT の版・デバッガーの有無・公式ビルドか・サービスの名前。同梱の 1.24.4 には CPU の名前・メモリの量は無い)、
    ///   RegisterEpLibraryStart/End(実行プロバイダーのライブラリの名前)、DriverInfo(表示アダプターの全部、別付けと内蔵の名前とドライバの版)。README にも同じ内容を書く。
    ///   DirectML.dll は、ORT とは別の ETW のプロバイダー(Microsoft.Windows.AI.MachineLearning.Dml)を持ち、この API では止まらない(ADR 0053・0055)。</item>
    /// <item>止めた状態は、ETW のセッションがこのプロセスの途中から始まると、ORT 自身が元に戻す(有効化の通知が、内部の旗を上書きする)。
    ///   そのため 1 回だけでなく、セッションを作るたびに呼び直す。呼びは内部の旗(bool)を false にするだけで、状態も費用も増えない。
    ///   呼び直しで止まるのは、そのあとに作るセッション。作ったあとの Run の途中で始まった ETW のセッションには、次にここを通るまで、イベントが出る。</item>
    /// <item>この呼びが例外になったときは、握りつぶさず、セッションの作成も例外で止まる(診断を止められないまま進めない)。</item>
    /// </list>
    /// </summary>
    internal static OrtEnv EnsureEnv()
    {
        OrtEnv env = OrtEnv.Instance();
        env.DisableTelemetryEvents();
        return env;
    }

    public static void VerifyImageSession(InferenceSession s) => Verify(s, "image", typeof(float), [1, 3, ImageSize, ImageSize]);

    /// <summary>入出力の名前・型・形が想定どおりでなければ、黙って誤読せず例外にする。</summary>
    private static void Verify(InferenceSession s, string inputName, Type inputType, int[] inputShape)
    {
        if (s.InputMetadata.Count != 1) throw new InvalidDataException($"入力が 1 つでない: {string.Join(",", s.InputMetadata.Keys)}");
        if (!s.InputMetadata.TryGetValue(inputName, out NodeMetadata? im)) throw new InvalidDataException($"入力 '{inputName}' が無い: {string.Join(",", s.InputMetadata.Keys)}");
        if (im.ElementType != inputType) throw new InvalidDataException($"入力 '{inputName}' の型が {im.ElementType}(想定 {inputType})");
        if (!im.Dimensions.AsSpan().SequenceEqual(inputShape)) throw new InvalidDataException($"入力 '{inputName}' の形が [{string.Join(",", im.Dimensions)}](想定 [{string.Join(",", inputShape)}])");
        if (s.OutputMetadata.Count != 1 || !s.OutputMetadata.TryGetValue("embedding", out NodeMetadata? om)) throw new InvalidDataException("出力が 'embedding' の 1 つだけでない");
        if (om.ElementType != typeof(float) || !om.Dimensions.AsSpan().SequenceEqual([1, ModelCatalog.EmbeddingDim]))
            throw new InvalidDataException($"出力 'embedding' の型・形が想定と違う: {om.ElementType} [{string.Join(",", om.Dimensions)}]");
    }

    /// <summary>形 [3,384,384] の float32(CHW)を入れて、モデルの出力(正規化前)を返す。</summary>
    public static float[] RunImage(InferenceSession s, float[] chwTensor)
    {
        var t = new DenseTensor<float>(chwTensor, [1, 3, ImageSize, ImageSize]);
        using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results = s.Run([NamedOnnxValue.CreateFromTensor("image", t)]);
        return ReadEmbedding(results);
    }

    /// <summary>64 個の id を入れて、モデルの出力(正規化前)を返す。</summary>
    public static float[] RunText(InferenceSession s, int[] ids)
    {
        var t = new DenseTensor<int>(ids, [1, Siglip2Tokenizer.ContextLength]);
        using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results = s.Run([NamedOnnxValue.CreateFromTensor("text", t)]);
        return ReadEmbedding(results);
    }

    private static float[] ReadEmbedding(IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results)
    {
        float[] v = results[0].AsEnumerable<float>().ToArray();
        if (v.Length != ModelCatalog.EmbeddingDim) throw new InvalidDataException($"埋め込みの長さが {v.Length}(想定 {ModelCatalog.EmbeddingDim})");
        return v;
    }
}
