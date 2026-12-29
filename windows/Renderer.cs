using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

/// A picture in memory that both the GPU copy and GDI+ can write to. Premultiplied, top row first.
sealed class Surface : IDisposable
{
    public readonly int w, h; public readonly IntPtr bits, dc; public readonly Bitmap bmp;
    readonly IntPtr dib, old;
    public Surface(int w, int h)
    {
        this.w = w; this.h = h; dc = Native.CreateCompatibleDC(IntPtr.Zero);
        var bi = new Native.BITMAPINFO { size = 40, w = w, h = -h, planes = 1, bpp = 32 };
        dib = Native.CreateDIBSection(dc, ref bi, 0, out bits, IntPtr.Zero, 0);
        if (dib == IntPtr.Zero) throw new InvalidOperationException("Windows could not make a picture of " + w + " x " + h);
        old = Native.SelectObject(dc, dib); bmp = new Bitmap(w, h, w * 4, PixelFormat.Format32bppPArgb, bits);
    }
    public unsafe void Clear() { var p = (uint*)bits; for (int i = 0; i < w * h; i++) p[i] = 0; }
    public unsafe void Fade(double alpha)
    {
        int k = (int)Math.Round(256 * Math.Max(0, Math.Min(1, alpha)));
        if (k >= 256) return;
        var p = (byte*)bits; int n = w * h * 4;
        for (int i = 0; i < n; i++) p[i] = (byte)((p[i] * k) >> 8);
    }
    public void Dispose() { bmp.Dispose(); Native.SelectObject(dc, old); Native.DeleteObject(dib); Native.DeleteDC(dc); }
}

/// Draws the cat with Direct3D 11, which every Windows 10 and 11 has. Without a graphics card it falls back to the processor.
sealed unsafe class Renderer
{
    static Renderer shared; static readonly object gate = new object();
    public static Renderer Shared { get { lock (gate) return shared ?? (shared = new Renderer()); } }
    public bool Software { get; private set; }

    IntPtr dev, ctx, vs, ps, cbU, cbP;
    sealed class Target { public int w, h; public IntPtr tex, rtv, staging; public long used; }
    readonly List<Target> targets = new List<Target>(); long clock;

    [StructLayout(LayoutKind.Sequential)] struct Tex2D { public int w, h, mips, array, format, sampleCount, sampleQuality, usage, bind, cpu, misc; }
    [StructLayout(LayoutKind.Sequential)] struct Buf { public int size, usage, bind, cpu, misc, stride; }
    [StructLayout(LayoutKind.Sequential)] struct Mapped { public IntPtr data; public int row, depth; }
    [StructLayout(LayoutKind.Sequential)] struct Viewport { public float x, y, w, h, min, max; }

    [DllImport("d3d11.dll")] static extern int D3D11CreateDevice(IntPtr adapter, int type, IntPtr sw, uint flags, IntPtr levels, uint nLevels, uint sdk, out IntPtr dev, out int level, out IntPtr ctx);
    [DllImport("d3dcompiler_47.dll")] static extern int D3DCompile(byte[] src, IntPtr n, string name, IntPtr defines, IntPtr include, string entry, string target, uint f1, uint f2, out IntPtr code, out IntPtr errors);

    static void* Fn(IntPtr o, int i) => (*(void***)o)[i];
    static void Ok(int hr, string what) { if (hr < 0) throw new InvalidOperationException(what + " failed (0x" + hr.ToString("X8") + ")"); }
    static void Release(ref IntPtr p) { if (p != IntPtr.Zero) { Marshal.Release(p); p = IntPtr.Zero; } }

    Renderer() { Create(); }
    void Create()
    {
        // 1 = graphics card, 5 = WARP, Windows' own software renderer
        int hr = D3D11CreateDevice(IntPtr.Zero, 1, IntPtr.Zero, 0x20, IntPtr.Zero, 0, 7, out dev, out _, out ctx);
        Software = hr < 0;
        if (hr < 0) Ok(D3D11CreateDevice(IntPtr.Zero, 5, IntPtr.Zero, 0x20, IntPtr.Zero, 0, 7, out dev, out _, out ctx), "Starting Direct3D 11");
        IntPtr a = Compile("vs", "vs_4_0"), b = Compile("fs", "ps_4_0"), s;
        Ok(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr*, int>)Fn(dev, 12))(dev, Ptr(a), Size(a), IntPtr.Zero, &s), "Vertex shader"); vs = s;
        Ok(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr*, int>)Fn(dev, 15))(dev, Ptr(b), Size(b), IntPtr.Zero, &s), "Pixel shader"); ps = s;
        Release(ref a); Release(ref b);
        cbU = Buffer(sizeof(Uniforms)); cbP = Buffer(sizeof(Prim) * 100);
    }
    void Reset()        // the graphics driver was updated or crashed: start over
    {
        foreach (var t in targets) Free(t);
        targets.Clear(); Release(ref cbU); Release(ref cbP); Release(ref vs); Release(ref ps); Release(ref ctx); Release(ref dev); Create();
    }
    static IntPtr Ptr(IntPtr blob) => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr>)Fn(blob, 3))(blob);
    static IntPtr Size(IntPtr blob) => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr>)Fn(blob, 4))(blob);
    static IntPtr Compile(string entry, string target)
    {
        byte[] src; using (var r = Assembly.GetExecutingAssembly().GetManifestResourceStream("cat.hlsl")) using (var m = new MemoryStream()) { r.CopyTo(m); src = m.ToArray(); }
        int hr = D3DCompile(src, (IntPtr)src.Length, "cat.hlsl", IntPtr.Zero, IntPtr.Zero, entry, target, 1 << 15, 0, out var code, out var err);
        if (hr < 0) throw new InvalidOperationException("Shader: " + (err == IntPtr.Zero ? hr.ToString("X8") : Marshal.PtrToStringAnsi(Ptr(err))));
        Release(ref err); return code;
    }
    IntPtr Buffer(int size)
    {
        var d = new Buf { size = (size + 15) / 16 * 16, bind = 4 }; IntPtr p;
        Ok(((delegate* unmanaged[Stdcall]<IntPtr, Buf*, IntPtr, IntPtr*, int>)Fn(dev, 3))(dev, &d, IntPtr.Zero, &p), "Buffer"); return p;
    }
    static void Free(Target t) { Release(ref t.rtv); Release(ref t.tex); Release(ref t.staging); }
    Target For(int w, int h)
    {
        var t = targets.Find(x => x.w == w && x.h == h);
        if (t == null)
        {
            if (targets.Count >= 6) { targets.Sort((a, b) => a.used.CompareTo(b.used)); Free(targets[0]); targets.RemoveAt(0); }
            t = new Target { w = w, h = h }; IntPtr p;
            var make = (delegate* unmanaged[Stdcall]<IntPtr, Tex2D*, IntPtr, IntPtr*, int>)Fn(dev, 5);
            var d = new Tex2D { w = w, h = h, mips = 1, array = 1, format = 87, sampleCount = 1, bind = 0x20 };       // BGRA, render target
            Ok(make(dev, &d, IntPtr.Zero, &p), "Texture"); t.tex = p;
            d.usage = 3; d.bind = 0; d.cpu = 0x20000;                                                                  // staging, readable
            Ok(make(dev, &d, IntPtr.Zero, &p), "Readback texture"); t.staging = p;
            Ok(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr*, int>)Fn(dev, 9))(dev, t.tex, IntPtr.Zero, &p), "Render target"); t.rtv = p;
            targets.Add(t);
        }
        t.used = ++clock; return t;
    }

    /// Fills the surface with one frame. `ox`, `oy` is the canvas point at the bottom left corner.
    public void Draw(RigFrame f, Surface to, float scale, float ox = 0, float oy = 0)
    {
        lock (this)
        {
            if (!Try(f, to, scale, ox, oy)) { Reset(); if (!Try(f, to, scale, ox, oy)) throw new InvalidOperationException("The graphics driver stopped responding"); }
        }
    }
    void SetupDraw(RigFrame f, int w, int h, float scale, float ox, float oy, IntPtr rtv)
    {
        var u = f.u; int n = Math.Min(100, f.prims.Count);
        u.view.x = scale; u.view.y = h; u.view.z = n; u.headC.x -= ox; u.headC.y -= oy;
        Prim* pr = stackalloc Prim[100];
        for (int i = 0; i < n; i++)
        {
            var q = f.prims[i];
            q.a.x -= ox; q.a.y -= oy; q.b.x -= ox; q.b.y -= oy; q.sh.x -= ox; q.sh.y -= oy; q.sh.z -= ox; q.sh.w -= oy; pr[i] = q;
        }
        var update = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, IntPtr, void*, uint, uint, void>)Fn(ctx, 48);
        update(ctx, cbU, 0, IntPtr.Zero, &u, 0, 0); update(ctx, cbP, 0, IntPtr.Zero, pr, 0, 0);
        IntPtr* cbs = stackalloc IntPtr[2]; cbs[0] = cbU; cbs[1] = cbP;
        var v = new Viewport { w = w, h = h, max = 1 };
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, IntPtr, void>)Fn(ctx, 33))(ctx, 1, &rtv, IntPtr.Zero);
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, Viewport*, void>)Fn(ctx, 44))(ctx, 1, &v);
        ((delegate* unmanaged[Stdcall]<IntPtr, int, void>)Fn(ctx, 24))(ctx, 4);
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, uint, void>)Fn(ctx, 11))(ctx, vs, IntPtr.Zero, 0);
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, uint, void>)Fn(ctx, 9))(ctx, ps, IntPtr.Zero, 0);
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, IntPtr*, void>)Fn(ctx, 16))(ctx, 0, 2, cbs);
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, void>)Fn(ctx, 13))(ctx, 3, 0);
    }
    bool Try(RigFrame f, Surface to, float scale, float ox, float oy)
    {
        Target t; try { t = For(to.w, to.h); } catch (InvalidOperationException) { return false; }
        SetupDraw(f, to.w, to.h, scale, ox, oy, t.rtv);
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, void>)Fn(ctx, 47))(ctx, t.staging, t.tex);
        Mapped m;
        if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, int, uint, Mapped*, int>)Fn(ctx, 14))(ctx, t.staging, 0, 1, 0, &m) < 0) return false;
        for (int y = 0; y < to.h; y++) System.Buffer.MemoryCopy((byte*)m.data + y * m.row, (byte*)to.bits + y * to.w * 4, to.w * 4, to.w * 4);
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>)Fn(ctx, 15))(ctx, t.staging, 0);
        return true;
    }

    // ---- DirectComposition support for the live overlay window ----
    [DllImport("dcomp.dll")] static extern int DCompositionCreateDevice(IntPtr dxgiDevice, ref Guid iid, out IntPtr dcompDevice);
    [StructLayout(LayoutKind.Sequential)] struct SwapChainDesc1 { public int w, h, format, stereo, sampleCount, sampleQuality; public uint usage; public int count, scaling, swapEffect, alphaMode; public uint flags; }

    public DCompTarget CreateDComp(IntPtr hwnd)
    {
        lock (this) return new DCompTarget(this, hwnd);
    }

    public sealed class DCompTarget : IDisposable
    {
        readonly Renderer r; readonly IntPtr hwnd;
        IntPtr dcomp, target, visual, swapChain, backTex, rtv;
        int w, h;

        internal DCompTarget(Renderer r, IntPtr hwnd)
        {
            this.r = r; this.hwnd = hwnd;
            Init();
        }
        void Init()
        {
            var iidDxgiDev = new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
            var iidFactory2 = new Guid("50c83a1c-e072-4c48-87b0-3630fa36a6d0");
            var iidDComp = new Guid("c37ea93a-e7aa-450d-b16f-9746cb0407f3");
            IntPtr dxgiDev = IntPtr.Zero, adapter = IntPtr.Zero, factory = IntPtr.Zero;
            try
            {
                Ok(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)Fn(r.dev, 0))(r.dev, &iidDxgiDev, &dxgiDev), "IDXGIDevice");
                Ok(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Fn(dxgiDev, 7))(dxgiDev, &adapter), "IDXGIAdapter");
                Ok(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)Fn(adapter, 6))(adapter, &iidFactory2, &factory), "IDXGIFactory2");
                Ok(DCompositionCreateDevice(dxgiDev, ref iidDComp, out dcomp), "DCompositionCreateDevice");
                var desc = new SwapChainDesc1 { w = 8, h = 8, format = 87, sampleCount = 1, usage = 0x20, count = 2, scaling = 0, swapEffect = 3, alphaMode = 1 };
                IntPtr sc;
                Ok(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, SwapChainDesc1*, IntPtr, IntPtr*, int>)Fn(factory, 24))(factory, r.dev, &desc, IntPtr.Zero, &sc), "CreateSwapChainForComposition");
                swapChain = sc;
                IntPtr tgt, vis;
                Ok(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, IntPtr*, int>)Fn(dcomp, 6))(dcomp, hwnd, 1, &tgt), "CreateTargetForHwnd");
                target = tgt;
                Ok(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Fn(dcomp, 7))(dcomp, &vis), "CreateVisual");
                visual = vis;
                Ok(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Fn(visual, 15))(visual, swapChain), "SetContent");
                Ok(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Fn(target, 3))(target, visual), "SetRoot");
                Ok(((delegate* unmanaged[Stdcall]<IntPtr, int>)Fn(dcomp, 3))(dcomp), "DComp Commit");
                w = 8; h = 8; BindBuffers();
            }
            finally { Release(ref factory); Release(ref adapter); Release(ref dxgiDev); }
        }
        void BindBuffers()
        {
            var iidTex = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
            IntPtr tex, view;
            Ok(((delegate* unmanaged[Stdcall]<IntPtr, uint, Guid*, IntPtr*, int>)Fn(swapChain, 9))(swapChain, 0, &iidTex, &tex), "SwapChain GetBuffer");
            backTex = tex;
            Ok(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr*, int>)Fn(r.dev, 9))(r.dev, backTex, IntPtr.Zero, &view), "SwapChain RTV");
            rtv = view;
        }
        void EnsureSize(int nw, int nh)
        {
            if (nw == w && nh == h && backTex != IntPtr.Zero) return;
            Release(ref rtv); Release(ref backTex);
            Ok(((delegate* unmanaged[Stdcall]<IntPtr, uint, int, int, int, uint, int>)Fn(swapChain, 13))(swapChain, 2, nw, nh, 87, 0), "ResizeBuffers");
            w = nw; h = nh; BindBuffers();
        }
        public void DrawDirect(RigFrame f, int nw, int nh, float scale, float ox, float oy)
        {
            lock (r)
            {
                try
                {
                    EnsureSize(nw, nh);
                    r.SetupDraw(f, nw, nh, scale, ox, oy, rtv);
                    Ok(((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, int>)Fn(swapChain, 8))(swapChain, 0, 0), "Present");
                }
                catch (InvalidOperationException) { Free(); r.Reset(); Init(); }
            }
        }
        public void Upload(Surface s)
        {
            lock (r)
            {
                try
                {
                    EnsureSize(s.w, s.h);
                    ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, IntPtr, void*, uint, uint, void>)Fn(r.ctx, 48))(r.ctx, backTex, 0, IntPtr.Zero, (void*)s.bits, (uint)(s.w * 4), 0);
                    Ok(((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, int>)Fn(swapChain, 8))(swapChain, 0, 0), "Present");
                }
                catch (InvalidOperationException) { Free(); r.Reset(); Init(); }
            }
        }
        public void Clear()
        {
            lock (r)
            {
                try
                {
                    EnsureSize(1, 1);
                    float* zero = stackalloc float[4]; zero[0] = zero[1] = zero[2] = zero[3] = 0;
                    ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, float*, void>)Fn(r.ctx, 50))(r.ctx, rtv, zero);
                    Ok(((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, int>)Fn(swapChain, 8))(swapChain, 0, 0), "Present");
                }
                catch (InvalidOperationException) { Free(); r.Reset(); Init(); }
            }
        }
        void Free() { Release(ref rtv); Release(ref backTex); Release(ref swapChain); Release(ref visual); Release(ref target); Release(ref dcomp); }
        public void Dispose() { lock (r) Free(); }
    }
}
