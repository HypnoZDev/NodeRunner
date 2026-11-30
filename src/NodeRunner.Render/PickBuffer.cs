using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace NodeRunner.Render;

// Off-screen image in which each object is drawn with its number instead of its colour (0 = nothing), to find the
// object under the mouse exactly as it is seen: through the holes of foliage, never behind a wall.
public sealed unsafe class PickBuffer : IDisposable
{
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly ID3D11Texture2D _staging;
    private ID3D11Texture2D? _target;
    private ID3D11RenderTargetView? _targetView;
    private ID3D11Texture2D? _depth;
    private ID3D11DepthStencilView? _depthView;
    private ID3D11Texture2D? _depthStaging;
    private int _width;
    private int _height;

    public PickBuffer(ID3D11Device device, ID3D11DeviceContext context)
    {
        _device = device;
        _context = context;
        // One pixel the CPU can read.
        _staging = device.CreateTexture2D(new Texture2DDescription
        {
            Width = 1,
            Height = 1,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.R32_UInt,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            CPUAccessFlags = CpuAccessFlags.Read,
        });
    }

    public void Begin(int width, int height)
    {
        if (width != _width || height != _height || _target is null)
            Create(Math.Max(1, width), Math.Max(1, height));

        _context.OMSetRenderTargets(_targetView!, _depthView);
        _context.RSSetViewport(new Viewport(0, 0, _width, _height));
        _context.ClearRenderTargetView(_targetView!, new Color4(0f, 0f, 0f, 0f));
        _context.ClearDepthStencilView(_depthView!, DepthStencilClearFlags.Depth, 0f, 0); // Reversed Z: 0 = far.
    }

    public uint Read(int x, int y)
    {
        if (_target is null || x < 0 || y < 0 || x >= _width || y >= _height)
            return 0;

        _context.CopySubresourceRegion(_staging, 0, 0, 0, 0, _target, 0, new Box(x, y, 0, x + 1, y + 1, 1));
        var map = _context.Map(_staging, 0, MapMode.Read);
        uint value = *(uint*)map.DataPointer;
        _context.Unmap(_staging, 0);
        return value;
    }

    // Every number drawn in the rectangle [x0, x1) x [y0, y1) by the last pick drawing (0 left out).
    public HashSet<uint> ReadRegion(int x0, int y0, int x1, int y1)
    {
        var numbers = new HashSet<uint>();
        x0 = Math.Clamp(x0, 0, _width);
        y0 = Math.Clamp(y0, 0, _height);
        x1 = Math.Clamp(x1, 0, _width);
        y1 = Math.Clamp(y1, 0, _height);
        if (_target is null || x1 <= x0 || y1 <= y0)
            return numbers;
        using var staging = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)(x1 - x0),
            Height = (uint)(y1 - y0),
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.R32_UInt,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            CPUAccessFlags = CpuAccessFlags.Read,
        });
        _context.CopySubresourceRegion(staging, 0, 0, 0, 0, _target, 0, new Box(x0, y0, 0, x1, y1, 1));
        var map = _context.Map(staging, 0, MapMode.Read);
        try
        {
            for (int y = 0; y < y1 - y0; y++)
            {
                var row = (uint*)((byte*)map.DataPointer + (long)y * map.RowPitch);
                for (int x = 0; x < x1 - x0; x++)
                    if (row[x] != 0)
                        numbers.Add(row[x]);
            }
        }
        finally
        {
            _context.Unmap(staging, 0);
        }
        return numbers;
    }

    // Depth drawn at pixel (x, y) by the last pick drawing (reversed Z: 0 = nothing, up to 1 = nearest), to find the
    // 3D point under a pixel.
    public float ReadDepth(int x, int y)
    {
        if (_depth is null || x < 0 || y < 0 || x >= _width || y >= _height)
            return 0f;
        _depthStaging ??= _device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)_width,
            Height = (uint)_height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.D32_Float,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            CPUAccessFlags = CpuAccessFlags.Read,
        });
        _context.CopyResource(_depthStaging, _depth);
        var map = _context.Map(_depthStaging, 0, MapMode.Read);
        float value = *(float*)((byte*)map.DataPointer + (long)y * map.RowPitch + x * 4);
        _context.Unmap(_depthStaging, 0);
        return value;
    }

    private void Create(int width, int height)
    {
        DisposeTargets();
        _width = width;
        _height = height;

        _target = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.R32_UInt,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget,
        });
        _targetView = _device.CreateRenderTargetView(_target);

        _depth = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.D32_Float,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.DepthStencil,
        });
        _depthView = _device.CreateDepthStencilView(_depth);
    }

    private void DisposeTargets()
    {
        _targetView?.Dispose();
        _target?.Dispose();
        _depthView?.Dispose();
        _depth?.Dispose();
        _depthStaging?.Dispose();
        _depthStaging = null;
        _targetView = null;
        _target = null;
        _depthView = null;
        _depth = null;
    }

    public void Dispose()
    {
        DisposeTargets();
        _staging.Dispose();
    }
}
