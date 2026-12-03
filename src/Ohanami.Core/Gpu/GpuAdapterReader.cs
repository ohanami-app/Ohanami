using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Ohanami.Core.Gpu;

// ======================================================================================================
// DXGI と DXCore を、P/Invoke と COM の vtable 呼びだけで読む(NuGet なし、unsafe なし。ADR 0054)。
// COM のオブジェクトは「先頭の 8 バイトが vtable へのポインタ」で、vtable の n 番目のポインタが n 番目のメソッド。
// 番号は、Windows SDK 10.0.26100.0 の dxgi.h と dxcore_interface.h の宣言の順(IUnknown の 3 つ(0〜2)のあとから、`virtual` の順に数える。
// テンプレートのオーバーロード(`template<class T> GetProperty` など)は vtable に入らないので数えない)。
// 手で数えた番号が 1 つ違うと、別のメソッドを呼び、黙って変な値を返すか落ちる。読んだ値が WMI の値と合うことを、この PC の実物で確かめてある
// (Windows のテスト GpuAdapterReaderTests も、読んだ値の矛盾を見張る)。失敗の道(DLL が無い・COM の呼びが失敗する)は、本物と同じ番号に関数を置いた
// 偽の COM のオブジェクトで、読む処理そのものを動かして試す(FakeCom)。そのため、工場を作る関数は、引数で差し替えられる。
// ======================================================================================================

/// <summary>DXGI が返す、1 つのアダプター。<see cref="Index"/> は EnumAdapters1 の番号で、ORT の DirectML EP の device_id と同じ。</summary>
internal sealed record DxgiAdapter(int Index, string Name, uint VendorId, uint DeviceId, ulong DedicatedBytes, long Luid, uint Flags);

/// <summary>
/// DXCore が返す、1 つのアダプター。ドライバーが支えていない性質は null(0 や false とは別に扱う。区別しないと、
/// 「内蔵でない」と読み違えて通してしまう)。<see cref="Unanswered"/> は、支えていなかった性質の名前(ログ用)。
/// </summary>
internal sealed record DxCoreAdapter(
    int Index, string Name, long Luid,
    bool? IsHardware, bool? IsIntegrated, bool? IsDetachable,
    ulong? DedicatedBytes, ulong? SharedBytes, ulong? DriverVersion,
    IReadOnlyList<string> Unanswered);

/// <summary>COM の呼びや DLL の読み込みが失敗した。<see cref="Stage"/> は、どの呼びか(利用者に出す文の細部に使う)。</summary>
internal sealed class GpuEnumerationException : Exception
{
    public GpuEnumerationException(string stage, int hresult, Exception? inner = null)
        : base($"{stage} が失敗した(HRESULT 0x{hresult:X8})。", inner)
    {
        Stage = stage;
        FailedHresult = hresult;
    }

    public GpuEnumerationException(string stage, string reason, Exception? inner = null)
        : base($"{stage} を呼べない: {reason}", inner) => Stage = stage;

    public string Stage { get; }

    /// <summary>COM の呼びが返した失敗の HRESULT。DLL が無いなど、HRESULT が無い失敗では null。</summary>
    public int? FailedHresult { get; }
}

/// <summary>COM の工場を作る関数(<c>CreateDXGIFactory1</c>・<c>DXCoreCreateAdapterFactory</c> と同じ形)。テストが、偽の工場に差し替える。</summary>
internal delegate int CreateFactoryFn(ref Guid riid, out IntPtr factory);

internal static class ComCall
{
    /// <summary>obj の vtable の slot 番目のメソッドを、デリゲートにして返す。</summary>
    public static T Method<T>(IntPtr obj, int slot) where T : Delegate
    {
        IntPtr vtable = Marshal.ReadIntPtr(obj);
        IntPtr fn = Marshal.ReadIntPtr(vtable, slot * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<T>(fn);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate uint ReleaseFn(IntPtr self);

    /// <summary>IUnknown::Release(2 番)。取得 1 つにつき 1 回、finally で呼ぶ。</summary>
    public static void Release(IntPtr obj)
    {
        if (obj != IntPtr.Zero) Method<ReleaseFn>(obj, 2)(obj);
    }

    public static void ThrowIfFailed(int hr, string what)
    {
        if (hr < 0) throw new GpuEnumerationException(what, hr);
    }

    /// <summary>
    /// 0 で埋めた、アンマネージドのバッファー。AllocHGlobal は 0 で埋めない。ドライバーが書かなかった部分(文字列の終端など)を、
    /// 残りの値として読まないようにする。
    /// </summary>
    public static IntPtr AllocZeroed(int size)
    {
        IntPtr p = Marshal.AllocHGlobal(Math.Max(size, 1));
        Marshal.Copy(new byte[Math.Max(size, 1)], 0, p, Math.Max(size, 1));
        return p;
    }
}

/// <summary>DXGI(EnumAdapters1)の一覧。DirectML の device_id は、この一覧の番号。</summary>
internal static class DxgiReader
{
    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr factory);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int EnumAdapters1Fn(IntPtr self, uint index, out IntPtr adapter);   // IDXGIFactory1 の 12 番(IUnknown 3 + IDXGIObject 4 + IDXGIFactory 5 のあと)
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int GetDesc1Fn(IntPtr self, out Desc1 desc);                      // IDXGIAdapter1 の 10 番(IUnknown 3 + IDXGIObject 4 + IDXGIAdapter 3 のあと)

    private const int DxgiErrorNotFound = unchecked((int)0x887A0002);   // DXGI_ERROR_NOT_FOUND
    private const int EnumAdapters1Slot = 12;
    private const int GetDesc1Slot = 10;

    // DXGI_ADAPTER_DESC1(dxgi.h)。SIZE_T は x64 で 8 バイト(x86 では合わない。製品は x64 だけ)。
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct Desc1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint VendorId, DeviceId, SubSysId, Revision;
        public nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public uint LuidLow; public int LuidHigh;
        public uint Flags;
    }

    public static long MakeLuid(int high, uint low) => ((long)high << 32) | low;

    /// <summary>DXGI の DLL が返す、IDXGIFactory1 の工場(本物)。</summary>
    internal static readonly CreateFactoryFn RealFactory = CreateDXGIFactory1;

    public static List<DxgiAdapter> List() => List(RealFactory);

    public static List<DxgiAdapter> List(CreateFactoryFn createFactory)
    {
        var iid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");   // IDXGIFactory1
        int hr;
        IntPtr factory;
        try { hr = createFactory(ref iid, out factory); }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new GpuEnumerationException("CreateDXGIFactory1", e.Message, e);
        }
        ComCall.ThrowIfFailed(hr, "CreateDXGIFactory1");
        try
        {
            var enumAdapters = ComCall.Method<EnumAdapters1Fn>(factory, EnumAdapters1Slot);
            var result = new List<DxgiAdapter>();
            for (uint i = 0; ; i++)
            {
                int enumHr = enumAdapters(factory, i, out IntPtr adapter);
                // 一覧の終わりは DXGI_ERROR_NOT_FOUND だけ。ほかの失敗(DXGI_ERROR_DEVICE_REMOVED など)や、S_FALSE(正の値)を「終わり」と読むと、
                // 一覧が途中で欠け、別の GPU を選ぶか、原因の分からない止まり方をする。HRESULT を付けて失敗にする
                if (enumHr == DxgiErrorNotFound) break;
                if (enumHr != 0) throw new GpuEnumerationException("IDXGIFactory1::EnumAdapters1", enumHr);
                try
                {
                    ComCall.ThrowIfFailed(ComCall.Method<GetDesc1Fn>(adapter, GetDesc1Slot)(adapter, out Desc1 d), "IDXGIAdapter1::GetDesc1");
                    result.Add(new DxgiAdapter((int)i, d.Description, d.VendorId, d.DeviceId, d.DedicatedVideoMemory, MakeLuid(d.LuidHigh, d.LuidLow), d.Flags));
                }
                finally { ComCall.Release(adapter); }
            }
            return result;
        }
        finally { ComCall.Release(factory); }
    }
}

/// <summary>DXCore の一覧。GPU の「実体があるか」「内蔵か」「ドライバーの版」は、DXGI からは読めないので、こちらで読む。</summary>
internal static class DxCoreReader
{
    [DllImport("dxcore.dll", ExactSpelling = true)]
    private static extern int DXCoreCreateAdapterFactory(ref Guid riid, out IntPtr factory);

    // IDXCoreAdapterFactory: CreateAdapterList = 3(IUnknown の 3 つのあとの、最初の `virtual`)
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int CreateAdapterListFn(IntPtr self, uint numAttributes, ref Guid filter, ref Guid riid, out IntPtr list);
    // IDXCoreAdapterList: GetAdapter = 3、GetAdapterCount = 4
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int GetAdapterFn(IntPtr self, uint index, ref Guid riid, out IntPtr adapter);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate uint GetAdapterCountFn(IntPtr self);
    // IDXCoreAdapter: IsValid = 3、IsAttributeSupported = 4、IsPropertySupported = 5、GetProperty = 6、GetPropertySize = 7。bool は C++ の bool(1 バイト)。
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate byte IsPropertySupportedFn(IntPtr self, uint property);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int GetPropertyFn(IntPtr self, uint property, nuint bufferSize, IntPtr data);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int GetPropertySizeFn(IntPtr self, uint property, out nuint size);

    private const int CreateAdapterListSlot = 3;
    private const int GetAdapterSlot = 3;
    private const int GetAdapterCountSlot = 4;
    private const int IsPropertySupportedSlot = 5;
    private const int GetPropertySlot = 6;
    private const int GetPropertySizeSlot = 7;

    // DXCoreAdapterProperty(dxcore_interface.h)。型と大きさ: InstanceLuid は LUID の 8 バイト、DriverVersion・メモリは uint64、
    // IsHardware などは C++ の bool(1 バイト。byte で読む)、DriverDescription は、末尾が NUL の ANSI の文字列(GetPropertySize で大きさを取る)。
    // 大きさを間違えると、GetProperty が E_INVALIDARG を返すか、隣の値を読む。
    private const uint InstanceLuid = 0, DriverVersion = 1, DriverDescription = 2, DedicatedAdapterMemory = 7, SharedSystemMemory = 9,
                       IsHardware = 11, IsIntegrated = 12, IsDetachable = 13;

    private static readonly Guid IidFactory = new("78ee5945-c36e-4b13-a669-005dd11c0f06");   // IDXCoreAdapterFactory
    private static readonly Guid IidList = new("526c7776-40e9-459b-b711-f32ad76dfc28");      // IDXCoreAdapterList
    private static readonly Guid IidAdapter = new("f0db4c7f-fe5a-42a2-bd62-f2a6cf6fc83e");   // IDXCoreAdapter

    /// <summary>D3D12 のグラフィックスに使えるアダプターの一覧(DirectML が使えるのは、これ)。</summary>
    public static readonly Guid AttributeD3D12Graphics = new("0c9ece4d-2f6e-4f01-8c96-e89e331b47b1");

    /// <summary>DXCore の DLL が返す、IDXCoreAdapterFactory の工場(本物)。</summary>
    internal static readonly CreateFactoryFn RealFactory = DXCoreCreateAdapterFactory;

    public static List<DxCoreAdapter> List(Guid attribute) => List(attribute, RealFactory);

    public static List<DxCoreAdapter> List(Guid attribute, CreateFactoryFn createFactory)
    {
        Guid iidFactory = IidFactory;
        int hr;
        IntPtr factory;
        try { hr = createFactory(ref iidFactory, out factory); }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new GpuEnumerationException("DXCoreCreateAdapterFactory", e.Message, e);
        }
        ComCall.ThrowIfFailed(hr, "DXCoreCreateAdapterFactory");
        try
        {
            Guid iidList = IidList, filter = attribute;
            ComCall.ThrowIfFailed(ComCall.Method<CreateAdapterListFn>(factory, CreateAdapterListSlot)(factory, 1, ref filter, ref iidList, out IntPtr list), "IDXCoreAdapterFactory::CreateAdapterList");
            try
            {
                uint count = ComCall.Method<GetAdapterCountFn>(list, GetAdapterCountSlot)(list);
                var getAdapter = ComCall.Method<GetAdapterFn>(list, GetAdapterSlot);
                var result = new List<DxCoreAdapter>();
                for (uint i = 0; i < count; i++)
                {
                    Guid iidAdapter = IidAdapter;
                    ComCall.ThrowIfFailed(getAdapter(list, i, ref iidAdapter, out IntPtr adapter), "IDXCoreAdapterList::GetAdapter");
                    try { result.Add(Read((int)i, adapter)); }
                    finally { ComCall.Release(adapter); }
                }
                return result;
            }
            finally { ComCall.Release(list); }
        }
        finally { ComCall.Release(factory); }
    }

    private static DxCoreAdapter Read(int index, IntPtr a)
    {
        var supported = ComCall.Method<IsPropertySupportedFn>(a, IsPropertySupportedSlot);
        var getProperty = ComCall.Method<GetPropertyFn>(a, GetPropertySlot);
        var getSize = ComCall.Method<GetPropertySizeFn>(a, GetPropertySizeSlot);
        var unanswered = new List<string>();

        // 支えていない性質は null にする。支えていない物の名前を、unanswered に控える
        T? Get<T>(uint property, string label) where T : unmanaged
        {
            if (supported(a, property) == 0)
            {
                unanswered.Add(label);
                return null;
            }
            int size = Marshal.SizeOf<T>();
            IntPtr buffer = ComCall.AllocZeroed(size);
            try
            {
                ComCall.ThrowIfFailed(getProperty(a, property, (nuint)size, buffer), $"IDXCoreAdapter::GetProperty({label})");
                return Marshal.PtrToStructure<T>(buffer);
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        string name = "";
        if (supported(a, DriverDescription) != 0)
        {
            ComCall.ThrowIfFailed(getSize(a, DriverDescription, out nuint size), "IDXCoreAdapter::GetPropertySize(名前)");
            IntPtr buffer = ComCall.AllocZeroed((int)size);
            try
            {
                ComCall.ThrowIfFailed(getProperty(a, DriverDescription, size, buffer), "IDXCoreAdapter::GetProperty(名前)");
                // 大きさで切る(ドライバーが終端を付けなくても、バッファーの外を読まない)。先頭の NUL までを名前にする
                string raw = size == 0 ? "" : Marshal.PtrToStringAnsi(buffer, (int)size);
                int nul = raw.IndexOf(' ', StringComparison.Ordinal);
                name = nul >= 0 ? raw[..nul] : raw;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        else
        {
            unanswered.Add("名前");
        }

        long luid = Get<long>(InstanceLuid, "LUID") ?? throw new GpuEnumerationException("IDXCoreAdapter::GetProperty(LUID)", "LUID が読めない。LUID が無いと、DXGI と突き合わせられない。");
        // bool は 1 バイトなので、byte で読んで 0 かどうかを見る
        bool? Flag(uint property, string label) => Get<byte>(property, label) is { } v ? v != 0 : null;
        bool? hardware = Flag(IsHardware, "実体があるか");
        bool? integrated = Flag(IsIntegrated, "内蔵か");
        bool? detachable = Flag(IsDetachable, "取り外せるか");
        ulong? dedicated = Get<ulong>(DedicatedAdapterMemory, "専用メモリ");
        ulong? shared = Get<ulong>(SharedSystemMemory, "共有メモリ");
        ulong? driver = Get<ulong>(DriverVersion, "ドライバーの版");
        return new DxCoreAdapter(index, name, luid, hardware, integrated, detachable, dedicated, shared, driver, unanswered);
    }

    /// <summary>DriverVersion(64 ビット)を、16 ビットずつの 4 つの数字(a.b.c.d)にする。</summary>
    public static string FormatDriverVersion(ulong v) =>
        string.Create(CultureInfo.InvariantCulture, $"{(v >> 48) & 0xFFFF}.{(v >> 32) & 0xFFFF}.{(v >> 16) & 0xFFFF}.{v & 0xFFFF}");
}
