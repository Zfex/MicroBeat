using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace TaskbarPlayer;

// Native Direct3D 11 + Direct2D 1.1 GPU renderer with premultiplied-alpha GDI interop
// Zero external NuGet dependencies; falls back cleanly to WARP and then GDI+ if unavailable.
static unsafe class Direct2DDevice
{
    static readonly object InitLock = new();
    static bool _initialized;
    static bool _available;
    static bool _isHardware;
    static IntPtr _d3dDevice;
    static IntPtr _d3dContext;
    static IntPtr _dxgiDevice;
    static IntPtr _d2dFactory;
    static IntPtr _d2dDevice;

    static readonly Guid IID_IDXGIDevice = new("54EC77FA-1377-44E6-8C32-88FD5F44C84C");
    static readonly Guid IID_ID2D1Factory1 = new("BB12D362-DAEE-4B9A-AA1D-14BA401CFA1F");

    const uint D3D_DRIVER_TYPE_HARDWARE = 1;
    const uint D3D_DRIVER_TYPE_WARP = 5;
    const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    const uint D3D11_SDK_VERSION = 7;
    const uint D2D1_FACTORY_TYPE_SINGLE_THREADED = 0;

    [DllImport("d3d11.dll")]
    static extern int D3D11CreateDevice(
        IntPtr pAdapter,
        uint driverType,
        IntPtr software,
        uint flags,
        uint* pFeatureLevels,
        uint featureLevels,
        uint sdkVersion,
        out IntPtr ppDevice,
        out uint pFeatureLevel,
        out IntPtr ppImmediateContext);

    [DllImport("d2d1.dll")]
    static extern int D2D1CreateFactory(
        uint factoryType,
        ref Guid riid,
        IntPtr pFactoryOptions,
        out IntPtr ppIFactory);

    public static bool IsAvailable
    {
        get
        {
            EnsureInitialized();
            return _available;
        }
    }

    public static bool IsHardwareGpu
    {
        get
        {
            EnsureInitialized();
            return _available && _isHardware;
        }
    }

    public static string BackendLabel
    {
        get
        {
            EnsureInitialized();
            if (!_available) return "GDI+";
            return _isHardware ? "Direct2D GPU" : "Direct2D WARP";
        }
    }

    internal static IntPtr D3DDevice => _d3dDevice;
    internal static IntPtr D2DFactory => _d2dFactory;
    internal static IntPtr D2DDevicePtr => _d2dDevice;

    public static bool EnsureInitialized()
    {
        if (_initialized) return _available;
        lock (InitLock)
        {
            if (_initialized) return _available;
            _initialized = true;
            _available = TryInitCore();
            return _available;
        }
    }

    public static void ResetOnDeviceLost()
    {
        lock (InitLock)
        {
            ReleaseCom(ref _d2dDevice);
            ReleaseCom(ref _d2dFactory);
            ReleaseCom(ref _dxgiDevice);
            ReleaseCom(ref _d3dContext);
            ReleaseCom(ref _d3dDevice);
            _initialized = false;
            _available = false;
            _isHardware = false;
        }
    }

    static bool TryInitCore()
    {
        try
        {
            uint* levels = stackalloc uint[] { 0xB100, 0xB000, 0xA100, 0xA000 }; // 11.1, 11.0, 10.1, 10.0
            int hr = D3D11CreateDevice(
                IntPtr.Zero, D3D_DRIVER_TYPE_HARDWARE, IntPtr.Zero,
                D3D11_CREATE_DEVICE_BGRA_SUPPORT, levels, 4, D3D11_SDK_VERSION,
                out _d3dDevice, out _, out _d3dContext);

            if (hr >= 0 && _d3dDevice != IntPtr.Zero)
            {
                _isHardware = true;
            }
            else
            {
                hr = D3D11CreateDevice(
                    IntPtr.Zero, D3D_DRIVER_TYPE_WARP, IntPtr.Zero,
                    D3D11_CREATE_DEVICE_BGRA_SUPPORT, levels, 4, D3D11_SDK_VERSION,
                    out _d3dDevice, out _, out _d3dContext);
                if (hr < 0 || _d3dDevice == IntPtr.Zero)
                    return false;
                _isHardware = false;
            }

            Guid iidDxgi = IID_IDXGIDevice;
            hr = QueryInterface(_d3dDevice, ref iidDxgi, out _dxgiDevice);
            if (hr < 0 || _dxgiDevice == IntPtr.Zero)
                return false;

            Guid iidFactory = IID_ID2D1Factory1;
            hr = D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, ref iidFactory, IntPtr.Zero, out _d2dFactory);
            if (hr < 0 || _d2dFactory == IntPtr.Zero)
                return false;

            // ID2D1Factory1::CreateDevice (vtable slot 17)
            var createDevice = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, out IntPtr, int>)GetVtbl(_d2dFactory)[17];
            hr = createDevice(_d2dFactory, _dxgiDevice, out _d2dDevice);
            return hr >= 0 && _d2dDevice != IntPtr.Zero;
        }
        catch
        {
            return false;
        }
    }

    internal static void** GetVtbl(IntPtr comPtr) => *(void***)comPtr;

    internal static int QueryInterface(IntPtr comPtr, ref Guid iid, out IntPtr result)
    {
        var qi = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, out IntPtr, int>)GetVtbl(comPtr)[0];
        fixed (Guid* pIid = &iid)
            return qi(comPtr, pIid, out result);
    }

    internal static void ReleaseCom(ref IntPtr comPtr)
    {
        IntPtr p = comPtr;
        comPtr = IntPtr.Zero;
        if (p != IntPtr.Zero)
        {
            try
            {
                var rel = (delegate* unmanaged[Stdcall]<IntPtr, uint>)GetVtbl(p)[2];
                rel(p);
            }
            catch { }
        }
    }
}

sealed unsafe class Direct2DSurface : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    struct D3D11_TEXTURE2D_DESC
    {
        public uint Width, Height, MipLevels, ArraySize, Format;
        public uint SampleCount, SampleQuality;
        public uint Usage, BindFlags, CPUAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct D2D1_PIXEL_FORMAT { public uint Format, AlphaMode; }

    [StructLayout(LayoutKind.Sequential)]
    struct D2D1_BITMAP_PROPERTIES1
    {
        public D2D1_PIXEL_FORMAT PixelFormat;
        public float DpiX, DpiY;
        public uint BitmapOptions;
        public IntPtr ColorContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct D2D1_SIZE_U { public uint Width, Height; }

    [StructLayout(LayoutKind.Sequential)]
    struct D2D1_POINT_2F { public float X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    struct D2D1_RECT_F { public float Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    struct D2D1_ROUNDED_RECT { public D2D1_RECT_F Rect; public float RadiusX, RadiusY; }

    [StructLayout(LayoutKind.Sequential)]
    struct D2D1_ELLIPSE { public D2D1_POINT_2F Point; public float RadiusX, RadiusY; }

    [StructLayout(LayoutKind.Sequential)]
    struct D2D1_COLOR_F { public float R, G, B, A; }

    [StructLayout(LayoutKind.Sequential)]
    struct D2D1_MATRIX_3X2_F { public float M11, M12, M21, M22, M31, M32; }

    [StructLayout(LayoutKind.Sequential)]
    struct D2D1_GRADIENT_STOP { public float Position; public D2D1_COLOR_F Color; }

    [StructLayout(LayoutKind.Sequential)]
    struct D2D1_LINEAR_GRADIENT_BRUSH_PROPERTIES { public D2D1_POINT_2F StartPoint, EndPoint; }

    [StructLayout(LayoutKind.Sequential)]
    struct D2D1_RADIAL_GRADIENT_BRUSH_PROPERTIES
    {
        public D2D1_POINT_2F Center, GradientOriginOffset;
        public float RadiusX, RadiusY;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct D2D1_LAYER_PARAMETERS
    {
        public D2D1_RECT_F ContentBounds;
        public IntPtr GeometricMask;
        public uint MaskAntialiasMode;
        public D2D1_MATRIX_3X2_F MaskTransform;
        public float Opacity;
        public IntPtr OpacityBrush;
        public uint LayerOptions;
    }

    static readonly Guid IID_IDXGISurface1 = new("4AE63092-6327-4C1B-80AE-BFE12EA32B86");
    const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87;
    const uint D2D1_ALPHA_MODE_PREMULTIPLIED = 1;
    const uint D3D11_BIND_RENDER_TARGET = 0x20;
    const uint D3D11_RESOURCE_MISC_GDI_COMPATIBLE = 0x200;
    const uint D2D1_BITMAP_OPTIONS_TARGET = 0x1;
    const uint D2D1_BITMAP_OPTIONS_CANNOT_DRAW = 0x2;
    const uint D2D1_BITMAP_OPTIONS_GDI_COMPATIBLE = 0x8;
    const int D2DERR_RECREATE_TARGET = unchecked((int)0x8899000C);

    IntPtr _dc;
    IntPtr _texture;
    IntPtr _dxgiSurface;
    IntPtr _targetBitmap;
    IntPtr _solidBrush;
    IntPtr _clipLayer;
    IntPtr _clipGeom;

    // Cached GPU bitmap for uploaded album art (avoids re-uploading pixels every frame)
    IntPtr _cachedBmp;
    Bitmap? _cachedBmpSrc;
    int _cachedBmpW, _cachedBmpH;

    int _width, _height;
    bool _inDraw;
    bool _disposed;

    public int Width => _width;
    public int Height => _height;

    static D2D1_COLOR_F ToD2DColor(Color c) => new()
    {
        R = c.R / 255f,
        G = c.G / 255f,
        B = c.B / 255f,
        A = c.A / 255f
    };

    static D2D1_MATRIX_3X2_F IdentityMatrix() => new() { M11 = 1f, M22 = 1f };

    public bool EnsureReady(int width, int height)
    {
        if (_disposed || width <= 0 || height <= 0) return false;
        if (!Direct2DDevice.EnsureInitialized()) return false;

        if (_dc != IntPtr.Zero && _targetBitmap != IntPtr.Zero && _width == width && _height == height)
            return true;

        try
        {
            if (_dc == IntPtr.Zero)
            {
                // ID2D1Device::CreateDeviceContext (slot 4)
                var createDc = (delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)Direct2DDevice.GetVtbl(Direct2DDevice.D2DDevicePtr)[4];
                if (createDc(Direct2DDevice.D2DDevicePtr, 0, out _dc) < 0 || _dc == IntPtr.Zero)
                    return false;

                // ID2D1RenderTarget::SetDpi (slot 51) — work in 1:1 physical pixels matching WinForms Graphics
                var setDpi = (delegate* unmanaged[Stdcall]<IntPtr, float, float, void>)Direct2DDevice.GetVtbl(_dc)[51];
                setDpi(_dc, 96f, 96f);

                // Create reusable solid brush (slot 8)
                var white = new D2D1_COLOR_F { R = 1, G = 1, B = 1, A = 1 };
                var createSolid = (delegate* unmanaged[Stdcall]<IntPtr, D2D1_COLOR_F*, IntPtr, out IntPtr, int>)Direct2DDevice.GetVtbl(_dc)[8];
                if (createSolid(_dc, &white, IntPtr.Zero, out _solidBrush) < 0)
                    return false;

                // Create reusable clip layer (slot 13)
                var createLayer = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, out IntPtr, int>)Direct2DDevice.GetVtbl(_dc)[13];
                createLayer(_dc, IntPtr.Zero, out _clipLayer);
            }

            ReleaseTarget();

            var texDesc = new D3D11_TEXTURE2D_DESC
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                SampleCount = 1,
                SampleQuality = 0,
                Usage = 0, // D3D11_USAGE_DEFAULT
                BindFlags = D3D11_BIND_RENDER_TARGET,
                CPUAccessFlags = 0,
                MiscFlags = D3D11_RESOURCE_MISC_GDI_COMPATIBLE
            };

            // ID3D11Device::CreateTexture2D (slot 5)
            var createTex = (delegate* unmanaged[Stdcall]<IntPtr, D3D11_TEXTURE2D_DESC*, IntPtr, out IntPtr, int>)Direct2DDevice.GetVtbl(Direct2DDevice.D3DDevice)[5];
            if (createTex(Direct2DDevice.D3DDevice, &texDesc, IntPtr.Zero, out _texture) < 0 || _texture == IntPtr.Zero)
                return false;

            Guid iidSurf = IID_IDXGISurface1;
            if (Direct2DDevice.QueryInterface(_texture, ref iidSurf, out _dxgiSurface) < 0 || _dxgiSurface == IntPtr.Zero)
                return false;

            var bmpProps = new D2D1_BITMAP_PROPERTIES1
            {
                PixelFormat = new D2D1_PIXEL_FORMAT { Format = DXGI_FORMAT_B8G8R8A8_UNORM, AlphaMode = D2D1_ALPHA_MODE_PREMULTIPLIED },
                DpiX = 96f,
                DpiY = 96f,
                BitmapOptions = D2D1_BITMAP_OPTIONS_TARGET | D2D1_BITMAP_OPTIONS_CANNOT_DRAW | D2D1_BITMAP_OPTIONS_GDI_COMPATIBLE,
                ColorContext = IntPtr.Zero
            };

            // ID2D1DeviceContext::CreateBitmapFromDxgiSurface (slot 62)
            var createBmp = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, D2D1_BITMAP_PROPERTIES1*, out IntPtr, int>)Direct2DDevice.GetVtbl(_dc)[62];
            if (createBmp(_dc, _dxgiSurface, &bmpProps, out _targetBitmap) < 0 || _targetBitmap == IntPtr.Zero)
                return false;

            // ID2D1DeviceContext::SetTarget (slot 74)
            var setTarget = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, void>)Direct2DDevice.GetVtbl(_dc)[74];
            setTarget(_dc, _targetBitmap);

            _width = width;
            _height = height;
            return true;
        }
        catch
        {
            ReleaseAll();
            return false;
        }
    }

    public bool BeginDraw()
    {
        if (_dc == IntPtr.Zero || _targetBitmap == IntPtr.Zero || _inDraw) return false;
        var begin = (delegate* unmanaged[Stdcall]<IntPtr, void>)Direct2DDevice.GetVtbl(_dc)[48];
        begin(_dc);
        _inDraw = true;

        var id = IdentityMatrix();
        var setTx = (delegate* unmanaged[Stdcall]<IntPtr, D2D1_MATRIX_3X2_F*, void>)Direct2DDevice.GetVtbl(_dc)[30];
        setTx(_dc, &id);

        var clearCol = new D2D1_COLOR_F { R = 0, G = 0, B = 0, A = 0 };
        var clear = (delegate* unmanaged[Stdcall]<IntPtr, D2D1_COLOR_F*, void>)Direct2DDevice.GetVtbl(_dc)[47];
        clear(_dc, &clearCol);
        return true;
    }

    public void SetIdentityTransform()
    {
        if (!_inDraw) return;
        var id = IdentityMatrix();
        var setTx = (delegate* unmanaged[Stdcall]<IntPtr, D2D1_MATRIX_3X2_F*, void>)Direct2DDevice.GetVtbl(_dc)[30];
        setTx(_dc, &id);
    }

    public void SetRotationTransform(float angleDeg, float cx, float cy)
    {
        if (!_inDraw) return;
        float rad = angleDeg * (MathF.PI / 180f);
        float c = MathF.Cos(rad);
        float s = MathF.Sin(rad);
        var m = new D2D1_MATRIX_3X2_F
        {
            M11 = c,
            M12 = s,
            M21 = -s,
            M22 = c,
            M31 = cx - cx * c + cy * s,
            M32 = cy - cx * s - cy * c
        };
        var setTx = (delegate* unmanaged[Stdcall]<IntPtr, D2D1_MATRIX_3X2_F*, void>)Direct2DDevice.GetVtbl(_dc)[30];
        setTx(_dc, &m);
    }

    void SetSolidColor(Color color)
    {
        var c = ToD2DColor(color);
        var setColor = (delegate* unmanaged[Stdcall]<IntPtr, D2D1_COLOR_F*, void>)Direct2DDevice.GetVtbl(_solidBrush)[8];
        setColor(_solidBrush, &c);
    }

    public void FillRoundedRect(float x, float y, float w, float h, float r, Color color)
    {
        if (!_inDraw || w <= 0 || h <= 0 || color.A == 0) return;
        SetSolidColor(color);
        var rr = new D2D1_ROUNDED_RECT
        {
            Rect = new D2D1_RECT_F { Left = x, Top = y, Right = x + w, Bottom = y + h },
            RadiusX = r,
            RadiusY = r
        };
        var fill = (delegate* unmanaged[Stdcall]<IntPtr, D2D1_ROUNDED_RECT*, IntPtr, void>)Direct2DDevice.GetVtbl(_dc)[19];
        fill(_dc, &rr, _solidBrush);
    }

    public void FillEllipse(float cx, float cy, float rx, float ry, Color color)
    {
        if (!_inDraw || rx <= 0 || ry <= 0 || color.A == 0) return;
        SetSolidColor(color);
        var el = new D2D1_ELLIPSE { Point = new D2D1_POINT_2F { X = cx, Y = cy }, RadiusX = rx, RadiusY = ry };
        var fill = (delegate* unmanaged[Stdcall]<IntPtr, D2D1_ELLIPSE*, IntPtr, void>)Direct2DDevice.GetVtbl(_dc)[21];
        fill(_dc, &el, _solidBrush);
    }

    public void DrawEllipse(float cx, float cy, float rx, float ry, Color color, float strokeWidth)
    {
        if (!_inDraw || rx <= 0 || ry <= 0 || color.A == 0) return;
        SetSolidColor(color);
        var el = new D2D1_ELLIPSE { Point = new D2D1_POINT_2F { X = cx, Y = cy }, RadiusX = rx, RadiusY = ry };
        var draw = (delegate* unmanaged[Stdcall]<IntPtr, D2D1_ELLIPSE*, IntPtr, float, IntPtr, void>)Direct2DDevice.GetVtbl(_dc)[20];
        draw(_dc, &el, _solidBrush, strokeWidth, IntPtr.Zero);
    }

    public void DrawLine(float x0, float y0, float x1, float y1, Color color, float strokeWidth)
    {
        if (!_inDraw || color.A == 0) return;
        SetSolidColor(color);
        var p0 = new D2D1_POINT_2F { X = x0, Y = y0 };
        var p1 = new D2D1_POINT_2F { X = x1, Y = y1 };
        var draw = (delegate* unmanaged[Stdcall]<IntPtr, D2D1_POINT_2F, D2D1_POINT_2F, IntPtr, float, IntPtr, void>)Direct2DDevice.GetVtbl(_dc)[15];
        draw(_dc, p0, p1, _solidBrush, strokeWidth, IntPtr.Zero);
    }

    public void FillRadialGlow(float cx, float cy, float rx, float ry, Color color, float centerAlpha01)
    {
        if (!_inDraw || rx <= 1f || ry <= 1f || centerAlpha01 <= 0.002f) return;

        D2D1_GRADIENT_STOP* stops = stackalloc D2D1_GRADIENT_STOP[3];
        stops[0] = new D2D1_GRADIENT_STOP { Position = 0f, Color = new D2D1_COLOR_F { R = color.R / 255f, G = color.G / 255f, B = color.B / 255f, A = Math.Clamp(centerAlpha01, 0f, 1f) } };
        stops[1] = new D2D1_GRADIENT_STOP { Position = 0.55f, Color = new D2D1_COLOR_F { R = color.R / 255f, G = color.G / 255f, B = color.B / 255f, A = Math.Clamp(centerAlpha01 * 0.42f, 0f, 1f) } };
        stops[2] = new D2D1_GRADIENT_STOP { Position = 1f, Color = new D2D1_COLOR_F { R = color.R / 255f, G = color.G / 255f, B = color.B / 255f, A = 0f } };

        IntPtr stopCol = IntPtr.Zero;
        IntPtr brush = IntPtr.Zero;
        try
        {
            var createStops = (delegate* unmanaged[Stdcall]<IntPtr, D2D1_GRADIENT_STOP*, uint, uint, uint, out IntPtr, int>)Direct2DDevice.GetVtbl(_dc)[9];
            if (createStops(_dc, stops, 3, 0, 0, out stopCol) < 0 || stopCol == IntPtr.Zero) return;

            var props = new D2D1_RADIAL_GRADIENT_BRUSH_PROPERTIES
            {
                Center = new D2D1_POINT_2F { X = cx, Y = cy },
                GradientOriginOffset = default,
                RadiusX = rx,
                RadiusY = ry
            };
            var createRadial = (delegate* unmanaged[Stdcall]<IntPtr, D2D1_RADIAL_GRADIENT_BRUSH_PROPERTIES*, IntPtr, IntPtr, out IntPtr, int>)Direct2DDevice.GetVtbl(_dc)[11];
            if (createRadial(_dc, &props, IntPtr.Zero, stopCol, out brush) < 0 || brush == IntPtr.Zero) return;

            var el = new D2D1_ELLIPSE { Point = props.Center, RadiusX = rx, RadiusY = ry };
            var fill = (delegate* unmanaged[Stdcall]<IntPtr, D2D1_ELLIPSE*, IntPtr, void>)Direct2DDevice.GetVtbl(_dc)[21];
            fill(_dc, &el, brush);
        }
        finally
        {
            Direct2DDevice.ReleaseCom(ref brush);
            Direct2DDevice.ReleaseCom(ref stopCol);
        }
    }

    public void FillLinearRect(float x, float y, float w, float h, Color startCol, Color endCol, bool diagonal = false)
    {
        if (!_inDraw || w <= 0 || h <= 0) return;

        D2D1_GRADIENT_STOP* stops = stackalloc D2D1_GRADIENT_STOP[2];
        stops[0] = new D2D1_GRADIENT_STOP { Position = 0f, Color = ToD2DColor(startCol) };
        stops[1] = new D2D1_GRADIENT_STOP { Position = 1f, Color = ToD2DColor(endCol) };

        IntPtr stopCol = IntPtr.Zero;
        IntPtr brush = IntPtr.Zero;
        try
        {
            var createStops = (delegate* unmanaged[Stdcall]<IntPtr, D2D1_GRADIENT_STOP*, uint, uint, uint, out IntPtr, int>)Direct2DDevice.GetVtbl(_dc)[9];
            if (createStops(_dc, stops, 2, 0, 0, out stopCol) < 0 || stopCol == IntPtr.Zero) return;

            var props = new D2D1_LINEAR_GRADIENT_BRUSH_PROPERTIES
            {
                StartPoint = new D2D1_POINT_2F { X = x, Y = y },
                EndPoint = new D2D1_POINT_2F { X = diagonal ? x + w : x, Y = y + h }
            };
            var createLin = (delegate* unmanaged[Stdcall]<IntPtr, D2D1_LINEAR_GRADIENT_BRUSH_PROPERTIES*, IntPtr, IntPtr, out IntPtr, int>)Direct2DDevice.GetVtbl(_dc)[10];
            if (createLin(_dc, &props, IntPtr.Zero, stopCol, out brush) < 0 || brush == IntPtr.Zero) return;

            var rect = new D2D1_RECT_F { Left = x, Top = y, Right = x + w, Bottom = y + h };
            var fill = (delegate* unmanaged[Stdcall]<IntPtr, D2D1_RECT_F*, IntPtr, void>)Direct2DDevice.GetVtbl(_dc)[17];
            fill(_dc, &rect, brush);
        }
        finally
        {
            Direct2DDevice.ReleaseCom(ref brush);
            Direct2DDevice.ReleaseCom(ref stopCol);
        }
    }

    public bool PushRoundedClip(float x, float y, float w, float h, float radius)
    {
        if (!_inDraw || _clipLayer == IntPtr.Zero) return false;
        Direct2DDevice.ReleaseCom(ref _clipGeom);

        var rr = new D2D1_ROUNDED_RECT
        {
            Rect = new D2D1_RECT_F { Left = x, Top = y, Right = x + w, Bottom = y + h },
            RadiusX = radius,
            RadiusY = radius
        };
        var createGeom = (delegate* unmanaged[Stdcall]<IntPtr, D2D1_ROUNDED_RECT*, out IntPtr, int>)Direct2DDevice.GetVtbl(Direct2DDevice.D2DFactory)[6];
        if (createGeom(Direct2DDevice.D2DFactory, &rr, out _clipGeom) < 0 || _clipGeom == IntPtr.Zero)
            return false;

        var lp = new D2D1_LAYER_PARAMETERS
        {
            ContentBounds = rr.Rect,
            GeometricMask = _clipGeom,
            MaskAntialiasMode = 0, // PER_PRIMITIVE
            MaskTransform = IdentityMatrix(),
            Opacity = 1f,
            OpacityBrush = IntPtr.Zero,
            LayerOptions = 0
        };
        var push = (delegate* unmanaged[Stdcall]<IntPtr, D2D1_LAYER_PARAMETERS*, IntPtr, void>)Direct2DDevice.GetVtbl(_dc)[40];
        push(_dc, &lp, _clipLayer);
        return true;
    }

    public bool PushEllipseClip(float cx, float cy, float rx, float ry)
    {
        if (!_inDraw || _clipLayer == IntPtr.Zero) return false;
        Direct2DDevice.ReleaseCom(ref _clipGeom);

        var el = new D2D1_ELLIPSE { Point = new D2D1_POINT_2F { X = cx, Y = cy }, RadiusX = rx, RadiusY = ry };
        var createGeom = (delegate* unmanaged[Stdcall]<IntPtr, D2D1_ELLIPSE*, out IntPtr, int>)Direct2DDevice.GetVtbl(Direct2DDevice.D2DFactory)[7];
        if (createGeom(Direct2DDevice.D2DFactory, &el, out _clipGeom) < 0 || _clipGeom == IntPtr.Zero)
            return false;

        var lp = new D2D1_LAYER_PARAMETERS
        {
            ContentBounds = new D2D1_RECT_F { Left = cx - rx - 1, Top = cy - ry - 1, Right = cx + rx + 1, Bottom = cy + ry + 1 },
            GeometricMask = _clipGeom,
            MaskAntialiasMode = 0,
            MaskTransform = IdentityMatrix(),
            Opacity = 1f,
            OpacityBrush = IntPtr.Zero,
            LayerOptions = 0
        };
        var push = (delegate* unmanaged[Stdcall]<IntPtr, D2D1_LAYER_PARAMETERS*, IntPtr, void>)Direct2DDevice.GetVtbl(_dc)[40];
        push(_dc, &lp, _clipLayer);
        return true;
    }

    public void PopClip()
    {
        if (!_inDraw) return;
        var pop = (delegate* unmanaged[Stdcall]<IntPtr, void>)Direct2DDevice.GetVtbl(_dc)[41];
        pop(_dc);
        Direct2DDevice.ReleaseCom(ref _clipGeom);
    }

    public bool DrawCachedGdiBitmap(Bitmap src, float dstX, float dstY, float dstW, float dstH, float opacity = 1f)
    {
        if (!_inDraw || src == null || opacity <= 0.005f) return false;
        if (!EnsureUploadedBitmap(src)) return false;

        var dst = new D2D1_RECT_F { Left = dstX, Top = dstY, Right = dstX + dstW, Bottom = dstY + dstH };
        var srcR = new D2D1_RECT_F { Left = 0, Top = 0, Right = _cachedBmpW, Bottom = _cachedBmpH };
        // ID2D1RenderTarget::DrawBitmap (slot 26), interpolation = 1 (LINEAR)
        var drawBmp = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, D2D1_RECT_F*, float, uint, D2D1_RECT_F*, void>)Direct2DDevice.GetVtbl(_dc)[26];
        drawBmp(_dc, _cachedBmp, &dst, Math.Clamp(opacity, 0f, 1f), 1u, &srcR);
        return true;
    }

    bool EnsureUploadedBitmap(Bitmap src)
    {
        if (_cachedBmp != IntPtr.Zero && ReferenceEquals(_cachedBmpSrc, src) && _cachedBmpW == src.Width && _cachedBmpH == src.Height)
            return true;

        int w = src.Width, h = src.Height;
        if (w <= 0 || h <= 0) return false;

        BitmapData? data = null;
        try
        {
            data = src.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            if (_cachedBmp == IntPtr.Zero || _cachedBmpW != w || _cachedBmpH != h)
            {
                Direct2DDevice.ReleaseCom(ref _cachedBmp);
                var props = new D2D1_BITMAP_PROPERTIES1
                {
                    PixelFormat = new D2D1_PIXEL_FORMAT { Format = DXGI_FORMAT_B8G8R8A8_UNORM, AlphaMode = D2D1_ALPHA_MODE_PREMULTIPLIED },
                    DpiX = 96f,
                    DpiY = 96f,
                    BitmapOptions = 0,
                    ColorContext = IntPtr.Zero
                };
                var size = new D2D1_SIZE_U { Width = (uint)w, Height = (uint)h };
                // ID2D1DeviceContext::CreateBitmap (slot 57)
                var createBmp = (delegate* unmanaged[Stdcall]<IntPtr, D2D1_SIZE_U, IntPtr, uint, D2D1_BITMAP_PROPERTIES1*, out IntPtr, int>)Direct2DDevice.GetVtbl(_dc)[57];
                if (createBmp(_dc, size, data.Scan0, (uint)Math.Abs(data.Stride), &props, out _cachedBmp) < 0 || _cachedBmp == IntPtr.Zero)
                    return false;
                _cachedBmpW = w;
                _cachedBmpH = h;
            }
            else
            {
                // ID2D1Bitmap::CopyFromMemory (slot 10)
                var copy = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, uint, int>)Direct2DDevice.GetVtbl(_cachedBmp)[10];
                if (copy(_cachedBmp, IntPtr.Zero, data.Scan0, (uint)Math.Abs(data.Stride)) < 0)
                    return false;
            }

            _cachedBmpSrc = src;
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (data != null)
            {
                try { src.UnlockBits(data); } catch { }
            }
        }
    }

    public bool EndDrawAndBlit(Graphics dest, int dstX, int dstY, int srcX = 0, int srcY = 0, int blitW = -1, int blitH = -1)
    {
        if (!_inDraw) return false;
        _inDraw = false;

        var end = (delegate* unmanaged[Stdcall]<IntPtr, out ulong, out ulong, int>)Direct2DDevice.GetVtbl(_dc)[49];
        int hr = end(_dc, out _, out _);
        if (hr < 0)
        {
            if (hr == D2DERR_RECREATE_TARGET)
            {
                ReleaseAll();
                Direct2DDevice.ResetOnDeviceLost();
            }
            return false;
        }

        int w = blitW > 0 ? Math.Min(blitW, _width - srcX) : (_width - srcX);
        int h = blitH > 0 ? Math.Min(blitH, _height - srcY) : (_height - srcY);
        if (w <= 0 || h <= 0 || _dxgiSurface == IntPtr.Zero) return true;

        // IDXGISurface1::GetDC (slot 11) and ReleaseDC (slot 12)
        var getDc = (delegate* unmanaged[Stdcall]<IntPtr, int, out IntPtr, int>)Direct2DDevice.GetVtbl(_dxgiSurface)[11];
        var relDc = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Direct2DDevice.GetVtbl(_dxgiSurface)[12];

        if (getDc(_dxgiSurface, 0, out IntPtr srcHdc) < 0 || srcHdc == IntPtr.Zero)
            return false;

        try
        {
            IntPtr dstHdc = dest.GetHdc();
            try
            {
                var blend = new NativeMethods.BLENDFUNCTION
                {
                    BlendOp = NativeMethods.AC_SRC_OVER,
                    BlendFlags = 0,
                    SourceConstantAlpha = 255,
                    AlphaFormat = NativeMethods.AC_SRC_ALPHA
                };
                return NativeMethods.AlphaBlend(dstHdc, dstX, dstY, w, h, srcHdc, srcX, srcY, w, h, blend);
            }
            finally
            {
                dest.ReleaseHdc(dstHdc);
            }
        }
        finally
        {
            relDc(_dxgiSurface, IntPtr.Zero);
        }
    }

    void ReleaseTarget()
    {
        if (_dc != IntPtr.Zero)
        {
            var setTarget = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, void>)Direct2DDevice.GetVtbl(_dc)[74];
            setTarget(_dc, IntPtr.Zero);
        }
        Direct2DDevice.ReleaseCom(ref _targetBitmap);
        Direct2DDevice.ReleaseCom(ref _dxgiSurface);
        Direct2DDevice.ReleaseCom(ref _texture);
        _width = 0;
        _height = 0;
    }

    void ReleaseAll()
    {
        _inDraw = false;
        Direct2DDevice.ReleaseCom(ref _clipGeom);
        Direct2DDevice.ReleaseCom(ref _cachedBmp);
        _cachedBmpSrc = null;
        ReleaseTarget();
        Direct2DDevice.ReleaseCom(ref _clipLayer);
        Direct2DDevice.ReleaseCom(ref _solidBrush);
        Direct2DDevice.ReleaseCom(ref _dc);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseAll();
    }
}
