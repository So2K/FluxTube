using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using FluxTube.Services;

namespace FluxTube;

/// <summary>
/// Native-AOT-safe Win32 OLE outgoing file drag-and-drop source.
/// Creates the genuine Windows Shell IDataObject (identical to Explorer) with native thumbnail/icon ghost
/// (IDragSourceHelper2 + IShellItemImageFactory) and a CF_HDROP fallback so downloaded files can be
/// dragged straight from FluxTube into Telegram, Discord, Explorer, browsers, DAWs, and video editors.
/// </summary>
internal static unsafe class FileDragSource
{
    private const uint DROPEFFECT_NONE = 0;
    private const uint DROPEFFECT_COPY = 1;
    private const uint DROPEFFECT_LINK = 4;
    private const uint MK_LBUTTON = 0x0001;
    private const ushort CF_HDROP = 15;
    private const uint DVASPECT_CONTENT = 1;
    private const uint TYMED_HGLOBAL = 1;
    private const uint CLSCTX_INPROC_SERVER = 1;
    private const uint DSH_ALLOWDROPDESCRIPTIONTEXT = 0x0001;
    private const int SIIGBF_BIGGERSIZEOK = 0x00000001;

    private const int S_OK = 0;
    private const int S_FALSE = 1;
    private const int DRAGDROP_S_DROP = 0x00040100;
    private const int DRAGDROP_S_CANCEL = 0x00040101;
    private const int DRAGDROP_S_USEDEFAULTCURSORS = 0x00040102;
    private const int E_NOTIMPL = unchecked((int)0x80004001);
    private const int E_NOINTERFACE = unchecked((int)0x80004002);
    private const int E_POINTER = unchecked((int)0x80004003);
    private const int E_OUTOFMEMORY = unchecked((int)0x8007000E);
    private const int E_INVALIDARG = unchecked((int)0x80070057);
    private const int DV_E_FORMATETC = unchecked((int)0x80040064);
    private const int OLE_E_ADVISENOTSUPPORTED = unchecked((int)0x80040003);

    private static readonly Guid IID_IUnknown = new("00000000-0000-0000-C000-000000000046");
    private static readonly Guid IID_IDataObject = new("0000010E-0000-0000-C000-000000000046");
    private static readonly Guid IID_IDropSource = new("00000121-0000-0000-C000-000000000046");
    private static readonly Guid IID_IEnumFORMATETC = new("00000103-0000-0000-C000-000000000046");
    private static readonly Guid IID_IShellFolder = new("000214E6-0000-0000-C000-000000000046");
    private static readonly Guid IID_IShellItemImageFactory = new("BCC18B79-BA16-442F-80C4-8A59C30C463B");
    private static readonly Guid CLSID_DragDropHelper = new("4657278A-411B-11D2-839A-00C04FD918D0");
    private static readonly Guid IID_IDragSourceHelper = new("DE5BF786-477A-11D2-839D-00C04FD918D0");
    private static readonly Guid IID_IDragSourceHelper2 = new("83E07D0D-0C5F-4163-BF1A-60B274051E40");

    public static bool IsDraggingOut { get; private set; }
    public static string? DraggingFile { get; private set; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE { public int cx, cy; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int bmType, bmWidth, bmHeight, bmWidthBytes;
        public ushort bmPlanes, bmBitsPixel;
        public nint bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SHDRAGIMAGE
    {
        public SIZE sizeDragImage;
        public W.POINT ptOffset;
        public nint hbmpDragImage;
        public uint crColorKey;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FORMATETC
    {
        public ushort cfFormat;
        public nint ptd;
        public uint dwAspect;
        public int lindex;
        public uint tymed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STGMEDIUM
    {
        public uint tymed;
        public nint hGlobal;
        public nint pUnkForRelease;
    }

    // ---- IDropSource COM object ----

    [StructLayout(LayoutKind.Sequential)]
    private struct DropSourceVtbl
    {
        public delegate* unmanaged[Stdcall]<void*, Guid*, void**, int> QueryInterface;
        public delegate* unmanaged[Stdcall]<void*, uint> AddRef;
        public delegate* unmanaged[Stdcall]<void*, uint> Release;
        public delegate* unmanaged[Stdcall]<void*, int, uint, int> QueryContinueDrag;
        public delegate* unmanaged[Stdcall]<void*, uint, int> GiveFeedback;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DropSourceObj
    {
        public DropSourceVtbl* Vtbl;
        public int RefCount;
    }

    // ---- Fallback CF_HDROP IDataObject + IEnumFORMATETC ----

    [StructLayout(LayoutKind.Sequential)]
    private struct DataObjVtbl
    {
        public delegate* unmanaged[Stdcall]<void*, Guid*, void**, int> QueryInterface;
        public delegate* unmanaged[Stdcall]<void*, uint> AddRef;
        public delegate* unmanaged[Stdcall]<void*, uint> Release;
        public delegate* unmanaged[Stdcall]<void*, FORMATETC*, STGMEDIUM*, int> GetData;
        public delegate* unmanaged[Stdcall]<void*, FORMATETC*, STGMEDIUM*, int> GetDataHere;
        public delegate* unmanaged[Stdcall]<void*, FORMATETC*, int> QueryGetData;
        public delegate* unmanaged[Stdcall]<void*, FORMATETC*, FORMATETC*, int> GetCanonicalFormatEtc;
        public delegate* unmanaged[Stdcall]<void*, FORMATETC*, STGMEDIUM*, int, int> SetData;
        public delegate* unmanaged[Stdcall]<void*, uint, void**, int> EnumFormatEtc;
        public delegate* unmanaged[Stdcall]<void*, FORMATETC*, uint, void*, uint*, int> DAdvise;
        public delegate* unmanaged[Stdcall]<void*, uint, int> DUnadvise;
        public delegate* unmanaged[Stdcall]<void*, void**, int> EnumDAdvise;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataObj
    {
        public DataObjVtbl* Vtbl;
        public int RefCount;
        public char* PathPtr;
        public int PathLen;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EnumFmtVtbl
    {
        public delegate* unmanaged[Stdcall]<void*, Guid*, void**, int> QueryInterface;
        public delegate* unmanaged[Stdcall]<void*, uint> AddRef;
        public delegate* unmanaged[Stdcall]<void*, uint> Release;
        public delegate* unmanaged[Stdcall]<void*, uint, FORMATETC*, uint*, int> Next;
        public delegate* unmanaged[Stdcall]<void*, uint, int> Skip;
        public delegate* unmanaged[Stdcall]<void*, int> Reset;
        public delegate* unmanaged[Stdcall]<void*, void**, int> Clone;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EnumFmtObj
    {
        public EnumFmtVtbl* Vtbl;
        public int RefCount;
        public int Index;
    }

    private static DropSourceVtbl* _dsVtbl;
    private static DataObjVtbl* _doVtbl;
    private static EnumFmtVtbl* _efVtbl;

    /// <summary>
    /// Starts a synchronous Win32 OLE drag-and-drop operation for the given local file.
    /// Must be called on the STA UI thread outside Gfx.Begin()/Gfx.End(), with mouse capture already released.
    /// Returns true if the target accepted the drop (DROPEFFECT_COPY or DROPEFFECT_LINK).
    /// </summary>
    public static bool DragFile(nint hwnd, string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return false;
        DropTarget.InitOle();

        var fullPath = Path.GetFullPath(filePath);
        void* pDataObj = CreateShellFileDataObject(hwnd, fullPath);
        if (pDataObj == null) pDataObj = CreateFallbackDataObject(fullPath);
        if (pDataObj == null) return false;

        void* pDropSource = CreateDropSource();
        if (pDropSource == null) { ComRelease(pDataObj); return false; }

        IsDraggingOut = true;
        DraggingFile = filePath;
        App.Invalidate();
        try
        {
            TryAttachDragImage(fullPath, pDataObj);
            uint effect = DROPEFFECT_NONE;
            // Allow COPY | LINK only (never MOVE) so dragging onto Desktop/Explorer never deletes the file from FluxTube's Downloads folder.
            int hr = W.DoDragDrop(pDataObj, pDropSource, DROPEFFECT_COPY | DROPEFFECT_LINK, &effect);
            return hr == DRAGDROP_S_DROP && effect != DROPEFFECT_NONE;
        }
        catch (Exception e)
        {
            Paths.Log("file drag: " + e.Message);
            return false;
        }
        finally
        {
            IsDraggingOut = false;
            DraggingFile = null;
            ComRelease(pDropSource);
            ComRelease(pDataObj);
        }
    }

    /// <summary>
    /// Headless self-test verifying Shell IDataObject creation, CF_HDROP Unicode path round-trip,
    /// IShellItemImageFactory + IDragSourceHelper2 ghost initialization, and IDropSource COM callbacks.
    /// </summary>
    public static int SelfTest(string? filePath = null)
    {
        string? tempFile = null;
        try
        {
            DropTarget.InitOle();
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                tempFile = Path.Combine(Path.GetTempPath(), "FluxTube_DragTest_тест⧸файл.txt");
                File.WriteAllText(tempFile, "FluxTube drag-out self-test");
                filePath = tempFile;
            }
            var fullPath = Path.GetFullPath(filePath);

            // 1. Primary Shell IDataObject
            void* pShell = CreateShellFileDataObject(0, fullPath);
            if (pShell == null) { Console.WriteLine("FAIL: CreateShellFileDataObject returned null"); return 1; }
            try
            {
                var roundTrip = ReadFirstHdropPath(pShell);
                if (!string.Equals(roundTrip, fullPath, StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine($"FAIL: Shell CF_HDROP mismatch: got '{roundTrip}', expected '{fullPath}'");
                    return 2;
                }
                bool imgOk = TryAttachDragImage(fullPath, pShell);
                Console.WriteLine($"PASS [1/3] Shell IDataObject CF_HDROP OK (ghostImage={imgOk}): {Path.GetFileName(roundTrip)}");
            }
            finally { ComRelease(pShell); }

            // 2. Fallback CF_HDROP IDataObject
            void* pFb = CreateFallbackDataObject(fullPath);
            if (pFb == null) { Console.WriteLine("FAIL: CreateFallbackDataObject returned null"); return 3; }
            try
            {
                var roundTrip = ReadFirstHdropPath(pFb);
                if (!string.Equals(roundTrip, fullPath, StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine($"FAIL: Fallback CF_HDROP mismatch: got '{roundTrip}', expected '{fullPath}'");
                    return 4;
                }
                Console.WriteLine($"PASS [2/3] Fallback IDataObject CF_HDROP OK: {Path.GetFileName(roundTrip)}");
            }
            finally { ComRelease(pFb); }

            // 3. IDropSource COM vtable checks
            void* pDs = CreateDropSource();
            if (pDs == null) { Console.WriteLine("FAIL: CreateDropSource returned null"); return 5; }
            try
            {
                var vtbl = *(void***)pDs;
                var qcd = (delegate* unmanaged[Stdcall]<void*, int, uint, int>)vtbl[3];
                var gf = (delegate* unmanaged[Stdcall]<void*, uint, int>)vtbl[4];
                if (qcd(pDs, 1, MK_LBUTTON) != DRAGDROP_S_CANCEL) { Console.WriteLine("FAIL: Escape did not cancel"); return 6; }
                if (qcd(pDs, 0, 0) != DRAGDROP_S_DROP) { Console.WriteLine("FAIL: LMB up did not drop"); return 7; }
                if (qcd(pDs, 0, MK_LBUTTON) != S_OK) { Console.WriteLine("FAIL: LMB down did not continue"); return 8; }
                if (gf(pDs, DROPEFFECT_COPY) != DRAGDROP_S_USEDEFAULTCURSORS) { Console.WriteLine("FAIL: GiveFeedback wrong hr"); return 9; }
                Console.WriteLine("PASS [3/3] IDropSource COM callbacks OK");
            }
            finally { ComRelease(pDs); }

            Console.WriteLine("ALL FILE DRAG SOURCE SELF-TESTS PASSED");
            return 0;
        }
        catch (Exception e)
        {
            Console.WriteLine("FAIL: " + e);
            return 10;
        }
        finally
        {
            if (tempFile != null) { try { File.Delete(tempFile); } catch { } }
        }
    }

    private static string? ReadFirstHdropPath(void* pDataObj)
    {
        var fmt = new FORMATETC { cfFormat = CF_HDROP, ptd = 0, dwAspect = DVASPECT_CONTENT, lindex = -1, tymed = TYMED_HGLOBAL };
        var vtbl = *(void***)pDataObj;
        var getData = (delegate* unmanaged[Stdcall]<void*, FORMATETC*, STGMEDIUM*, int>)vtbl[3];
        STGMEDIUM med = default;
        if (getData(pDataObj, &fmt, &med) < 0) return null;
        try
        {
            if (med.tymed != TYMED_HGLOBAL || med.hGlobal == 0) return null;
            uint count = W.DragQueryFileW(med.hGlobal, 0xFFFFFFFF, null, 0);
            if (count == 0) return null;
            uint needed = W.DragQueryFileW(med.hGlobal, 0, null, 0);
            if (needed == 0 || needed > 4096) return null;
            var buf = stackalloc char[(int)needed + 1];
            uint got = W.DragQueryFileW(med.hGlobal, 0, buf, needed + 1);
            return got > 0 ? new string(buf, 0, (int)got) : null;
        }
        finally { W.ReleaseStgMedium(&med); }
    }

    private static void ComRelease(void* punk)
    {
        if (punk == null) return;
        var vtbl = *(void***)punk;
        if (vtbl == null) return;
        var rel = (delegate* unmanaged[Stdcall]<void*, uint>)vtbl[2];
        rel(punk);
    }

    private static void* CreateShellFileDataObject(nint hwnd, string fullPath)
    {
        void* pidlFull = null;
        int hr = W.SHParseDisplayName(fullPath, 0, &pidlFull, 0, null);
        if (hr < 0 || pidlFull == null) return null;
        try
        {
            Guid iidFolder = IID_IShellFolder;
            void* pFolder = null;
            void* pidlChild = null;
            hr = W.SHBindToParent(pidlFull, &iidFolder, &pFolder, &pidlChild);
            if (hr < 0 || pFolder == null || pidlChild == null) return null;
            try
            {
                Guid iidDataObj = IID_IDataObject;
                void* pDataObj = null;
                var vtbl = *(void***)pFolder;
                // IShellFolder::GetUIObjectOf is vtable slot 10
                var getUIObjectOf = (delegate* unmanaged[Stdcall]<void*, nint, uint, void**, Guid*, uint*, void**, int>)vtbl[10];
                hr = getUIObjectOf(pFolder, hwnd, 1, &pidlChild, &iidDataObj, null, &pDataObj);
                return hr >= 0 ? pDataObj : null;
            }
            finally { ComRelease(pFolder); }
        }
        finally { W.CoTaskMemFree(pidlFull); }
    }

    private static bool TryAttachDragImage(string fullPath, void* pDataObj)
    {
        nint hbm = CreateShellPreviewBitmap(fullPath, out int w, out int h);
        if (hbm == 0 || w <= 0 || h <= 0)
        {
            if (hbm != 0) W.DeleteObject(hbm);
            return false;
        }

        Guid clsid = CLSID_DragDropHelper;
        Guid iid2 = IID_IDragSourceHelper2;
        void* pHelper = null;
        bool isV2 = true;
        int hr = W.CoCreateInstance(&clsid, 0, CLSCTX_INPROC_SERVER, &iid2, &pHelper);
        if (hr < 0 || pHelper == null)
        {
            isV2 = false;
            Guid iid1 = IID_IDragSourceHelper;
            hr = W.CoCreateInstance(&clsid, 0, CLSCTX_INPROC_SERVER, &iid1, &pHelper);
        }
        if (hr < 0 || pHelper == null)
        {
            W.DeleteObject(hbm);
            return false;
        }

        try
        {
            var vtbl = *(void***)pHelper;
            if (isV2)
            {
                // IDragSourceHelper2::SetFlags is vtable slot 5 (enables Explorer "Copy to ..." tooltip)
                var setFlags = (delegate* unmanaged[Stdcall]<void*, uint, int>)vtbl[5];
                setFlags(pHelper, DSH_ALLOWDROPDESCRIPTIONTEXT);
            }
            var shdi = new SHDRAGIMAGE
            {
                sizeDragImage = new SIZE { cx = w, cy = h },
                ptOffset = new W.POINT { X = w / 2, Y = h / 2 },
                hbmpDragImage = hbm,
                crColorKey = 0xFFFFFFFFu,
            };
            // IDragSourceHelper::InitializeFromBitmap is vtable slot 3 (takes ownership of hbm on S_OK)
            var initFromBmp = (delegate* unmanaged[Stdcall]<void*, SHDRAGIMAGE*, void*, int>)vtbl[3];
            hr = initFromBmp(pHelper, &shdi, pDataObj);
            if (hr < 0)
            {
                W.DeleteObject(hbm);
                return false;
            }
            return true;
        }
        finally { ComRelease(pHelper); }
    }

    private static nint CreateShellPreviewBitmap(string fullPath, out int w, out int h)
    {
        w = h = 0;
        Guid iidFactory = IID_IShellItemImageFactory;
        void* pFactory = null;
        int hr = W.SHCreateItemFromParsingName(fullPath, 0, &iidFactory, &pFactory);
        if (hr < 0 || pFactory == null) return 0;
        try
        {
            var vtbl = *(void***)pFactory;
            // IShellItemImageFactory::GetImage is vtable slot 3
            var getImage = (delegate* unmanaged[Stdcall]<void*, SIZE, int, nint*, int>)vtbl[3];
            nint hbm = 0;
            hr = getImage(pFactory, new SIZE { cx = 96, cy = 96 }, SIIGBF_BIGGERSIZEOK, &hbm);
            if (hr < 0 || hbm == 0) return 0;
            BITMAP bmp = default;
            if (W.GetObjectW(hbm, sizeof(BITMAP), &bmp) == 0 || bmp.bmWidth <= 0 || bmp.bmHeight <= 0)
            {
                W.DeleteObject(hbm);
                return 0;
            }
            w = bmp.bmWidth;
            h = bmp.bmHeight;
            return hbm;
        }
        finally { ComRelease(pFactory); }
    }

    // ---- IDropSource implementation ----

    private static void* CreateDropSource()
    {
        if (_dsVtbl == null)
        {
            _dsVtbl = (DropSourceVtbl*)NativeMemory.AllocZeroed((nuint)sizeof(DropSourceVtbl));
            _dsVtbl->QueryInterface = &DsQueryInterface;
            _dsVtbl->AddRef = &DsAddRef;
            _dsVtbl->Release = &DsRelease;
            _dsVtbl->QueryContinueDrag = &DsQueryContinueDrag;
            _dsVtbl->GiveFeedback = &DsGiveFeedback;
        }
        var obj = (DropSourceObj*)NativeMemory.AllocZeroed((nuint)sizeof(DropSourceObj));
        obj->Vtbl = _dsVtbl;
        obj->RefCount = 1;
        return obj;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DsQueryInterface(void* self, Guid* riid, void** ppv)
    {
        if (ppv == null) return E_POINTER;
        if (riid != null && (*riid == IID_IUnknown || *riid == IID_IDropSource))
        {
            *ppv = self;
            Interlocked.Increment(ref ((DropSourceObj*)self)->RefCount);
            return S_OK;
        }
        *ppv = null;
        return E_NOINTERFACE;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint DsAddRef(void* self) => (uint)Interlocked.Increment(ref ((DropSourceObj*)self)->RefCount);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint DsRelease(void* self)
    {
        int n = Interlocked.Decrement(ref ((DropSourceObj*)self)->RefCount);
        if (n <= 0) NativeMemory.Free(self);
        return (uint)Math.Max(0, n);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DsQueryContinueDrag(void* self, int fEscapePressed, uint grfKeyState)
    {
        if (fEscapePressed != 0) return DRAGDROP_S_CANCEL;
        if ((grfKeyState & MK_LBUTTON) == 0) return DRAGDROP_S_DROP;
        return S_OK;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DsGiveFeedback(void* self, uint dwEffect) => DRAGDROP_S_USEDEFAULTCURSORS;

    // ---- Fallback CF_HDROP IDataObject implementation ----

    private static void* CreateFallbackDataObject(string fullPath)
    {
        if (_doVtbl == null)
        {
            _doVtbl = (DataObjVtbl*)NativeMemory.AllocZeroed((nuint)sizeof(DataObjVtbl));
            _doVtbl->QueryInterface = &DoQueryInterface;
            _doVtbl->AddRef = &DoAddRef;
            _doVtbl->Release = &DoRelease;
            _doVtbl->GetData = &DoGetData;
            _doVtbl->GetDataHere = &DoGetDataHere;
            _doVtbl->QueryGetData = &DoQueryGetData;
            _doVtbl->GetCanonicalFormatEtc = &DoGetCanonicalFormatEtc;
            _doVtbl->SetData = &DoSetData;
            _doVtbl->EnumFormatEtc = &DoEnumFormatEtc;
            _doVtbl->DAdvise = &DoDAdvise;
            _doVtbl->DUnadvise = &DoDUnadvise;
            _doVtbl->EnumDAdvise = &DoEnumDAdvise;
        }
        var obj = (DataObj*)NativeMemory.AllocZeroed((nuint)sizeof(DataObj));
        obj->Vtbl = _doVtbl;
        obj->RefCount = 1;
        obj->PathLen = fullPath.Length;
        obj->PathPtr = (char*)NativeMemory.Alloc((nuint)((fullPath.Length + 1) * sizeof(char)));
        fullPath.AsSpan().CopyTo(new Span<char>(obj->PathPtr, fullPath.Length));
        obj->PathPtr[fullPath.Length] = '\0';
        return obj;
    }

    private static bool IsHdropFormat(FORMATETC* f)
        => f != null && f->cfFormat == CF_HDROP && (f->tymed & TYMED_HGLOBAL) != 0 && (f->dwAspect == DVASPECT_CONTENT || f->dwAspect == 0) && f->lindex == -1;

    private static nint AllocHdrop(char* path, int len)
    {
        const int headerBytes = 20;
        nuint total = (nuint)(headerBytes + (len + 2) * sizeof(char));
        var h = W.GlobalAlloc(0x0042 /*GMEM_MOVEABLE | GMEM_ZEROINIT*/, total);
        if (h == 0) return 0;
        var p = (byte*)W.GlobalLock(h);
        if (p == null) { W.GlobalFree(h); return 0; }
        try
        {
            *(uint*)p = headerBytes;
            *(uint*)(p + 16) = 1; // fWide = TRUE
            var dst = (char*)(p + headerBytes);
            Buffer.MemoryCopy(path, dst, (long)(len * sizeof(char)), (long)(len * sizeof(char)));
            dst[len] = '\0';
            dst[len + 1] = '\0';
        }
        finally { W.GlobalUnlock(h); }
        return h;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DoQueryInterface(void* self, Guid* riid, void** ppv)
    {
        if (ppv == null) return E_POINTER;
        if (riid != null && (*riid == IID_IUnknown || *riid == IID_IDataObject))
        {
            *ppv = self;
            Interlocked.Increment(ref ((DataObj*)self)->RefCount);
            return S_OK;
        }
        *ppv = null;
        return E_NOINTERFACE;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint DoAddRef(void* self) => (uint)Interlocked.Increment(ref ((DataObj*)self)->RefCount);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint DoRelease(void* self)
    {
        var o = (DataObj*)self;
        int n = Interlocked.Decrement(ref o->RefCount);
        if (n <= 0)
        {
            if (o->PathPtr != null) NativeMemory.Free(o->PathPtr);
            NativeMemory.Free(o);
        }
        return (uint)Math.Max(0, n);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DoGetData(void* self, FORMATETC* pFmt, STGMEDIUM* pMed)
    {
        if (pMed == null) return E_POINTER;
        *pMed = default;
        if (!IsHdropFormat(pFmt)) return DV_E_FORMATETC;
        var o = (DataObj*)self;
        var h = AllocHdrop(o->PathPtr, o->PathLen);
        if (h == 0) return E_OUTOFMEMORY;
        pMed->tymed = TYMED_HGLOBAL;
        pMed->hGlobal = h;
        pMed->pUnkForRelease = 0;
        return S_OK;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DoGetDataHere(void* self, FORMATETC* pFmt, STGMEDIUM* pMed) => E_NOTIMPL;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DoQueryGetData(void* self, FORMATETC* pFmt) => IsHdropFormat(pFmt) ? S_OK : DV_E_FORMATETC;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DoGetCanonicalFormatEtc(void* self, FORMATETC* pIn, FORMATETC* pOut)
    {
        if (pOut != null) { *pOut = pIn != null ? *pIn : default; pOut->ptd = 0; }
        return unchecked((int)0x00040130); // DATA_S_SAMEFORMATETC
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DoSetData(void* self, FORMATETC* pFmt, STGMEDIUM* pMed, int fRelease) => E_NOTIMPL;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DoEnumFormatEtc(void* self, uint dwDirection, void** ppEnum)
    {
        if (ppEnum == null) return E_POINTER;
        *ppEnum = null;
        if (dwDirection != 1 /*DATADIR_GET*/) return E_NOTIMPL;
        *ppEnum = CreateEnumFormatEtc(0);
        return S_OK;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DoDAdvise(void* self, FORMATETC* pFmt, uint advf, void* pSink, uint* pConn) => OLE_E_ADVISENOTSUPPORTED;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DoDUnadvise(void* self, uint dwConn) => OLE_E_ADVISENOTSUPPORTED;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DoEnumDAdvise(void* self, void** ppEnum) => OLE_E_ADVISENOTSUPPORTED;

    // ---- IEnumFORMATETC implementation ----

    private static void* CreateEnumFormatEtc(int index)
    {
        if (_efVtbl == null)
        {
            _efVtbl = (EnumFmtVtbl*)NativeMemory.AllocZeroed((nuint)sizeof(EnumFmtVtbl));
            _efVtbl->QueryInterface = &EfQueryInterface;
            _efVtbl->AddRef = &EfAddRef;
            _efVtbl->Release = &EfRelease;
            _efVtbl->Next = &EfNext;
            _efVtbl->Skip = &EfSkip;
            _efVtbl->Reset = &EfReset;
            _efVtbl->Clone = &EfClone;
        }
        var obj = (EnumFmtObj*)NativeMemory.AllocZeroed((nuint)sizeof(EnumFmtObj));
        obj->Vtbl = _efVtbl;
        obj->RefCount = 1;
        obj->Index = index;
        return obj;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int EfQueryInterface(void* self, Guid* riid, void** ppv)
    {
        if (ppv == null) return E_POINTER;
        if (riid != null && (*riid == IID_IUnknown || *riid == IID_IEnumFORMATETC))
        {
            *ppv = self;
            Interlocked.Increment(ref ((EnumFmtObj*)self)->RefCount);
            return S_OK;
        }
        *ppv = null;
        return E_NOINTERFACE;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint EfAddRef(void* self) => (uint)Interlocked.Increment(ref ((EnumFmtObj*)self)->RefCount);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint EfRelease(void* self)
    {
        int n = Interlocked.Decrement(ref ((EnumFmtObj*)self)->RefCount);
        if (n <= 0) NativeMemory.Free(self);
        return (uint)Math.Max(0, n);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int EfNext(void* self, uint celt, FORMATETC* rgelt, uint* pceltFetched)
    {
        if (rgelt == null) return E_INVALIDARG;
        var o = (EnumFmtObj*)self;
        uint fetched = 0;
        if (celt > 0 && o->Index == 0)
        {
            rgelt[0] = new FORMATETC { cfFormat = CF_HDROP, ptd = 0, dwAspect = DVASPECT_CONTENT, lindex = -1, tymed = TYMED_HGLOBAL };
            o->Index = 1;
            fetched = 1;
        }
        if (pceltFetched != null) *pceltFetched = fetched;
        return fetched == celt ? S_OK : S_FALSE;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int EfSkip(void* self, uint celt)
    {
        var o = (EnumFmtObj*)self;
        int next = o->Index + (int)celt;
        if (next > 1) { o->Index = 1; return S_FALSE; }
        o->Index = next;
        return S_OK;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int EfReset(void* self) { ((EnumFmtObj*)self)->Index = 0; return S_OK; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int EfClone(void* self, void** ppEnum)
    {
        if (ppEnum == null) return E_POINTER;
        *ppEnum = CreateEnumFormatEtc(((EnumFmtObj*)self)->Index);
        return S_OK;
    }
}
