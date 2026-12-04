using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using Ohanami.Core.Gpu;
using Xunit;

namespace Ohanami.Core.Tests.Gpu;

/// <summary>
/// 偽の COM のオブジェクト。本物と同じ番号(vtable の n 番目)に関数を置いたオブジェクトを作り、読む処理(DxgiReader・DxCoreReader)そのものを動かして、
/// 失敗の道と、読みの型・大きさを試す。番号をリーダーが間違えれば、ここで別の関数が呼ばれて、テストが落ちる。
/// 取得と解放(Release = 2 番)の数も数え、解放の漏れを見張る。
/// </summary>
internal sealed class FakeCom : IDisposable
{

    public const int NotFound = unchecked((int)0x887A0002);        // DXGI_ERROR_NOT_FOUND
    public const int DeviceRemoved = unchecked((int)0x887A0005);   // DXGI_ERROR_DEVICE_REMOVED
    public const int InvalidArg = unchecked((int)0x80070057);      // E_INVALIDARG
    public const int Fail = unchecked((int)0x80004005);            // E_FAIL

    // 期待する IID・属性。リーダーの定数とは別に、ここにリテラルで書く(リーダーが間違えれば、偽の関数が E_INVALIDARG を返して、テストが落ちる)
    private static readonly Guid IidDxgiFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid IidDxCoreFactory = new("78ee5945-c36e-4b13-a669-005dd11c0f06");
    private static readonly Guid IidDxCoreList = new("526c7776-40e9-459b-b711-f32ad76dfc28");
    private static readonly Guid IidDxCoreAdapter = new("f0db4c7f-fe5a-42a2-bd62-f2a6cf6fc83e");
    private static readonly Guid AttributeD3D12Graphics = new("0c9ece4d-2f6e-4f01-8c96-e89e331b47b1");

    private readonly List<IntPtr> _memory = [];
    private readonly List<Delegate> _keep = [];
    private readonly Dictionary<IntPtr, int> _outstanding = [];
    private readonly ComCall.ReleaseFn _release;

    public FakeCom()
    {
        _release = self =>
        {
            _outstanding[self]--;
            return (uint)Math.Max(_outstanding[self], 0);
        };
    }

    /// <summary>vtable に、Release(2 番)と、指定の番号の関数を置いたオブジェクトを作る(取得が 1 つ)。</summary>
    public IntPtr NewObject(int slotCount, params (int Slot, Delegate Fn)[] slots)
    {
        IntPtr vtable = Alloc(slotCount * IntPtr.Size);
        Marshal.WriteIntPtr(vtable, 2 * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(_release));
        foreach ((int slot, Delegate fn) in slots)
        {
            _keep.Add(fn);
            Marshal.WriteIntPtr(vtable, slot * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(fn));
        }
        IntPtr obj = Alloc(IntPtr.Size);
        Marshal.WriteIntPtr(obj, vtable);
        _outstanding[obj] = 1;
        return obj;
    }

    private IntPtr Alloc(int size)
    {
        IntPtr p = Marshal.AllocHGlobal(size);
        Marshal.Copy(new byte[size], 0, p, size);
        _memory.Add(p);
        return p;
    }

    /// <summary>作った COM のオブジェクトが、すべて解放されている(取得と解放の数が合う)。</summary>
    public void AssertAllReleased()
    {
        foreach (KeyValuePair<IntPtr, int> kv in _outstanding) Assert.Equal(0, kv.Value);
    }

    public void Dispose()
    {
        foreach (IntPtr p in _memory) Marshal.FreeHGlobal(p);
        _memory.Clear();
    }

    // ---- DXGI ----

    /// <summary>EnumAdapters1 の答えを、番号順に並べた物。並びの外の番号は DXGI_ERROR_NOT_FOUND。<c>Hr</c> が 0 でなければ、その HRESULT を返す。</summary>
    public readonly record struct DxgiEntry(int Hr, string Name = "", ulong DedicatedBytes = 0, long Luid = 0, int GetDescHr = 0);

    public CreateFactoryFn DxgiFactory(params DxgiEntry[] entries)
    {
        IntPtr factory = NewObject(16, (12, new DxgiReader.EnumAdapters1Fn((IntPtr self, uint index, out IntPtr adapter) =>
        {
            adapter = IntPtr.Zero;
            if (index >= entries.Length) return NotFound;
            DxgiEntry e = entries[index];
            if (e.Hr != 0) return e.Hr;
            adapter = NewObject(12, (10, new DxgiReader.GetDesc1Fn((IntPtr s, out DxgiReader.Desc1 desc) =>
            {
                desc = new DxgiReader.Desc1
                {
                    Description = e.Name,
                    DedicatedVideoMemory = (nuint)e.DedicatedBytes,
                    LuidLow = (uint)e.Luid,
                    LuidHigh = (int)(e.Luid >> 32),
                };
                return e.GetDescHr;
            })));
            return 0;
        })));
        return Factory(factory, IidDxgiFactory1);
    }

    // ---- DXCore ----

    /// <summary>DXCore のアダプターの 1 つ。<c>Properties</c>: 性質の番号 → 値のバイト列(null は、ドライバーが支えていない)。<c>FailingProperties</c>: GetProperty が失敗する番号。</summary>
    public sealed record DxCoreEntry(IReadOnlyDictionary<uint, byte[]?> Properties, int GetAdapterHr = 0, ISet<uint>? FailingProperties = null, int GetSizeHr = 0);

    public CreateFactoryFn DxCoreFactory(params DxCoreEntry[] entries)
    {
        IntPtr list = NewObject(8,
            (3, new DxCoreReader.GetAdapterFn((IntPtr self, uint index, ref Guid riid, out IntPtr adapter) =>
            {
                adapter = IntPtr.Zero;
                if (riid != IidDxCoreAdapter) return InvalidArg;
                DxCoreEntry e = entries[index];
                if (e.GetAdapterHr != 0) return e.GetAdapterHr;
                adapter = NewObject(10,
                    (5, new DxCoreReader.IsPropertySupportedFn((IntPtr s, uint p) => (byte)(e.Properties.TryGetValue(p, out byte[]? v) && v is not null ? 1 : 0))),
                    (6, new DxCoreReader.GetPropertyFn((IntPtr s, uint p, nuint size, IntPtr data) =>
                    {
                        if (e.FailingProperties?.Contains(p) == true) return Fail;
                        byte[] v = e.Properties[p]!;
                        if ((int)size != v.Length) return InvalidArg;   // 大きさを間違えれば、本物の DXCore と同じに E_INVALIDARG
                        Marshal.Copy(v, 0, data, v.Length);
                        return 0;
                    })),
                    (7, new DxCoreReader.GetPropertySizeFn((IntPtr s, uint p, out nuint size) =>
                    {
                        size = (nuint)(e.Properties[p]?.Length ?? 0);
                        return e.GetSizeHr;
                    })));
                return 0;
            })),
            (4, new DxCoreReader.GetAdapterCountFn(_ => (uint)entries.Length)));
        IntPtr factory = NewObject(8, (3, new DxCoreReader.CreateAdapterListFn((IntPtr self, uint n, ref Guid filter, ref Guid riid, out IntPtr l) =>
        {
            l = IntPtr.Zero;
            if (n != 1 || filter != AttributeD3D12Graphics || riid != IidDxCoreList) return InvalidArg;
            l = list;
            return 0;
        })));
        return Factory(factory, IidDxCoreFactory);
    }

    /// <summary>1 つの GPU の性質を、DXCore が返す大きさのバイト列にする。</summary>
    public static DxCoreEntry Adapter(string name, long luid, bool hardware = true, bool? integrated = false, ulong? dedicated = 8UL << 30, ulong? driver = 0x0020_0000_0010_0001UL,
        bool nameWithoutTerminator = false)
    {
        byte[] ansi = Encoding.ASCII.GetBytes(name);
        byte[] nameBytes = nameWithoutTerminator ? ansi : [.. ansi, 0, 0, 0];   // 終端と、その後ろの余り(本物は、大きさを多めに返すことがある)
        return new DxCoreEntry(new Dictionary<uint, byte[]?>
        {
            [0] = BitConverter.GetBytes(luid),
            [1] = driver is { } d ? BitConverter.GetBytes(d) : null,
            [2] = nameBytes,
            [7] = dedicated is { } m ? BitConverter.GetBytes(m) : null,
            [9] = null,   // 共有メモリ: 答えない
            [11] = [hardware ? (byte)1 : (byte)0],
            [12] = integrated is { } i ? [i ? (byte)1 : (byte)0] : null,
            [13] = [0],
        });
    }

    private static CreateFactoryFn Factory(IntPtr factory, Guid expectedIid) => (ref Guid riid, out IntPtr f) =>
    {
        f = IntPtr.Zero;
        if (riid != expectedIid) return InvalidArg;
        f = factory;
        return 0;
    };

    /// <summary>工場を作る呼びが失敗する(HRESULT)。</summary>
    public static CreateFactoryFn FailingFactory(int hr) => (ref Guid riid, out IntPtr f) =>
    {
        f = IntPtr.Zero;
        return hr;
    };

    /// <summary>DLL が無い(本物の P/Invoke が投げる DllNotFoundException)。</summary>
    public static CreateFactoryFn MissingDll(string dll) => (ref Guid riid, out IntPtr f) => throw new DllNotFoundException($"{dll} を読み込めません。");
}
